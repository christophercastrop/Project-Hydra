using CaeManager.Application.Common;
using CaeManager.Application.Inbound.AutorizacionesLectura;
using CaeManager.Application.Inbound.ConsentimientoLectura;
using CaeManager.Application.Inbound.ConsentimientoLectura.Commands.ContinuarSinAutorizarLectura;
using CaeManager.Application.Inbound.ConsentimientoLectura.Commands.RevocarConsentimientoLectura;
using CaeManager.Application.Inbound.ConsentimientoLectura.Queries.ObtenerPrimerAccesoTec;
using CaeManager.Application.Plataforma;
using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.ConsentimientoLectura;
using CaeManager.Infrastructure.Identity;
using CaeManager.Infrastructure.Inbound.Persistence;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Xunit;

namespace CaeManager.IntegrationTests.Inbound.AutorizacionesLectura;

/// <summary>
/// El primer acceso bajo <c>cae_app_runtime</c>: continuar sin autorizar no da lectura, su constancia ni se cambia ni se borra
/// ni se cruza de Tenant, y autorizar y continuar a la vez se ponen en fila. OTRO_TEC empieza sin ninguna respuesta.
/// </summary>
public partial class ConsentimientoLecturaCommandsBajoRuntimeTests
{
    private const string EmpresaOtroTec = "Otra Empresa contratista";

    [Fact]
    public async Task Continuar_sin_autorizar_no_da_lectura_y_la_ventana_no_vuelve()
    {
        var revocar = new RevocarConsentimientoLecturaCommand(await ConsentimientoVigenteAsync());
        (await EjecutarAsync(_tec.Id, _usuarioTec, (c, u, t) => RevocarGlobal(c, u, t).Handle(revocar, default))).EsExitoso.Should().BeTrue();
        await NoLeeAsync("control: sin autorización vigente");
        // Solo la identidad propietaria puede escribirla aquí: el Command la negaría, porque TEC ya respondió.
        await SqlPropietarioAsync(SqlContinuar(_tec.Id, _usuarioTec));
        await NoLeeAsync("una constancia de continuar sin autorizar no es un permiso");

        await PrepararOtroTecAsync();
        (await VentanaAsync(_otroTec.Id, _usuarioOtroTec)).Should().Be(
            new PrimerAccesoTecDto(TextoAutorizacionUnica.Vigente.Version, new EmpresaAutorizanteTec(EmpresaOtroTec, "B10380236", _empresaOtroTec)));
        (await ContinuarAsync(_usuarioOtroTec)).EsExitoso.Should().BeTrue();
        (await ContinuarAsync(_usuarioOtroTec)).EsExitoso.Should().BeTrue("repetirla no es un error");

        (await ContinuacionesAsync(_otroTec.Id)).Should().Be(1);
        (await ConsentimientosAsync(_otroTec.Id)).Should().BeEmpty();
        // Mutantes: no auditarla, auditar la repetida o dejar rastro de una concesión que no hubo.
        var rastro = (await AuditoriaAsync(_otroTec.Id)).Should().ContainSingle().Subject;
        (rastro.Tipo, rastro.ActorReal).Should().Be((nameof(ContinuacionSinAutorizacion), _usuarioOtroTec));
        rastro.Despues.Should().Contain(TextoAutorizacionUnica.Vigente.Version);
        (await VentanaAsync(_otroTec.Id, _usuarioOtroTec)).Should().BeNull();
        (await EjecutarAsync(_otroTec.Id, _usuarioOtroTec, (c, u, t) => Dar(c, u, t).Handle(SolicitudOtraEmpresa(), default)))
            .EsExitoso.Should().BeTrue("desde «Quién lee mis documentos» se puede autorizar después");
    }

    [Fact]
    public async Task El_runtime_no_cambia_ni_borra_la_constancia_ni_la_ve_o_escribe_en_otro_Tenant()
    {
        await PrepararOtroTecAsync();
        (await ContinuarAsync(_usuarioOtroTec)).EsExitoso.Should().BeTrue();

        await using (var propio = Contexto(_otroTec.Id, _usuarioOtroTec))
        {
            (await propio.ContinuacionesSinAutorizacion.CountAsync()).Should().Be(1, "control: la suya sí la ve");
            await SinPrivilegioAsync(() => propio.Database.ExecuteSqlRawAsync(
                """UPDATE public."ContinuacionesSinAutorizacion" SET "VersionTexto" = 'otra'"""));
            await SinPrivilegioAsync(() => propio.Database.ExecuteSqlRawAsync("""DELETE FROM public."ContinuacionesSinAutorizacion" """));
        }

        await using (var ajeno = Contexto(_tec.Id, _usuarioTec))
        {
            (await ajeno.ContinuacionesSinAutorizacion.IgnoreQueryFilters().CountAsync()).Should().Be(0, "lo oculta la RLS, no el filtro");
            await SinPrivilegioAsync(() => ajeno.Database.ExecuteSqlRawAsync(SqlContinuar(_otroTec.Id, _usuarioTec, "cruzada")));
        }

        (await ContinuacionesAsync(_otroTec.Id)).Should().Be(1);

        static async Task SinPrivilegioAsync(Func<Task> escribir) =>
            (await escribir.Should().ThrowAsync<PostgresException>()).Which.SqlState.Should().Be(PostgresErrorCodes.InsufficientPrivilege);
    }

    [Fact]
    public async Task Un_permiso_dado_con_la_version_anterior_sigue_dando_lectura_y_conserva_su_version()
    {
        // Mutantes: exigir la versión vigente para leer, o reescribir la aceptada.
        var revocar = new RevocarConsentimientoLecturaCommand(await ConsentimientoVigenteAsync());
        (await EjecutarAsync(_tec.Id, _usuarioTec, (c, u, t) => RevocarGlobal(c, u, t).Handle(revocar, default))).EsExitoso.Should().BeTrue();
        await NoLeeAsync("control: sin permiso vigente");
        await PrepararOtroTecAsync();
        (await VentanaAsync(_otroTec.Id, _usuarioOtroTec)).Should().NotBeNull("control: a quien no respondió sí se le ofrece");
        await SqlPropietarioAsync($"""
            INSERT INTO public."ConsentimientosLecturaDocumental" ("Id", "TenantId", "OtorgadoPorUsuarioId", "OtorgadoEnUtc", "VersionTexto", "EmpresaId")
            VALUES ('{Guid.NewGuid()}', '{_tec.Id}', '{_usuarioTec}', now(), 'AU-TEC 0.1', '{_empresaTec}'),
                   ('{Guid.NewGuid()}', '{_otroTec.Id}', '{_usuarioOtroTec}', now(), 'AU-TEC 0.1', NULL)
            """);

        await LeeAsync("con la Empresa propia elegida, la versión anterior del texto no impide la lectura");
        (await VentanaAsync(_otroTec.Id, _usuarioOtroTec)).Should().BeNull("con un permiso vigente no se vuelve a pedir");
        (await ConsentimientosAsync(_tec.Id)).Where(c => !c.Revocado).Should().Equal(("AU-TEC 0.1", false));
    }

    [Theory]
    [InlineData("otra autoriza", "Continuar", "ConsentimientoLectura.YaDado")]
    [InlineData("otra continúa", "Dar", "ConsentimientoLectura.YaDecidido")]
    [InlineData("otra continúa", "Continuar", null)]
    [InlineData("otra autoriza", "Dar", "ConsentimientoLectura.YaDado")]
    [InlineData("pierde el rol", "Dar", "propia")]
    [InlineData("pierde el rol", "Continuar", "propia")]
    [InlineData("se suspende", "Dar", "Tenant.Suspendido")]
    [InlineData("se suspende", "Continuar", "Tenant.Suspendido")]
    public async Task Quien_espera_el_candado_decide_con_lo_que_se_confirmo_mientras_tanto(string mientras, string comando, string? error)
    {
        // Mutantes: quitar el candado (terminaría sin esperar), leer antes de tomarlo o no revalidar la cuenta.
        await PrepararOtroTecAsync();
        await using var conexion = new NpgsqlConnection(_cadena);
        await conexion.OpenAsync();
        await using var transaccion = await conexion.BeginTransactionAsync();
        await SqlAsync(conexion,
            $"SELECT pg_advisory_xact_lock(hashtextextended('{ConsentimientoLecturaRepository.EspacioCandadoDeDecision}{_otroTec.Id}', 0))");

        var respuesta = comando == "Dar" ? AutorizarDesdeLaVentanaAsync(_usuarioOtroTec) : ContinuarAsync(_usuarioOtroTec);
        await EsperarAlguienEnElCandadoAsync(respuesta);
        await SqlAsync(conexion, mientras switch
        {
            "otra autoriza" => $"""
                INSERT INTO public."ConsentimientosLecturaDocumental" ("Id", "TenantId", "OtorgadoPorUsuarioId", "OtorgadoEnUtc", "VersionTexto")
                VALUES ('{Guid.NewGuid()}', '{_otroTec.Id}', '{Guid.NewGuid()}', now(), '{TextoAutorizacionUnica.Vigente.Version}')
                """,
            "otra continúa" => SqlContinuar(_otroTec.Id, Guid.NewGuid()),
            "se suspende" => $"""UPDATE public."Tenants" SET "Estado" = 'Suspendido' WHERE "Id" = '{_otroTec.Id}'""",
            _ => $"""DELETE FROM public."AspNetUserRoles" WHERE "UserId" = '{_usuarioOtroTec}'""",
        });
        await transaccion.CommitAsync();

        var resultado = await respuesta.WaitAsync(TimeSpan.FromSeconds(30));
        (resultado.EsExitoso ? null : resultado.Error.Codigo).Should().Be(
            error == "propia" ? AutorizacionLecturaAutoridad.SoloAdministradorConCuentaPropia.Codigo : error);
        (await ContinuacionesAsync(_otroTec.Id) + (await ConsentimientosAsync(_otroTec.Id)).Count).Should().Be(mientras is "pierde el rol" or "se suspende" ? 0 : 1);
    }

    [Theory]
    [InlineData("Dar", "Dar")]
    [InlineData("Continuar", "Continuar")]
    [InlineData("Dar", "Continuar")]
    public async Task Dos_Administradores_que_responden_a_la_vez_dejan_una_sola_respuesta(string primera, string segunda)
    {
        await PrepararOtroTecAsync();
        var otraAdministradora = Guid.NewGuid();
        await using (var siembra = Contexto(_otroTec.Id))
        {
            Cuenta(siembra, otraAdministradora, _otroTec.Id, await siembra.Roles.Where(r => r.Name == Roles.Administrador).Select(r => r.Id).SingleAsync());
            await siembra.SaveChangesAsync();
        }

        var resultados = await Task.WhenAll(Responder(primera, _usuarioOtroTec), Responder(segunda, otraAdministradora));

        (await ContinuacionesAsync(_otroTec.Id) + (await ConsentimientosAsync(_otroTec.Id)).Count).Should().Be(1);
        resultados.Count(r => r.EsExitoso).Should().Be(primera == "Continuar" && segunda == "Continuar" ? 2 : 1);

        Task<Result> Responder(string comando, Guid usuario) => comando == "Dar" ? AutorizarDesdeLaVentanaAsync(usuario) : ContinuarAsync(usuario);
    }

    private async Task PrepararOtroTecAsync()
    {
        await SembrarPropiaDelOtroTecAsync();
        await SqlPropietarioAsync($"""UPDATE public."Tenants" SET "EsParticipanteTec" = true WHERE "Id" = '{_otroTec.Id}'""");
    }

    private Task<Result> AutorizarDesdeLaVentanaAsync(Guid usuario) => EjecutarAsync(_otroTec.Id, usuario,
        (c, u, t) => Dar(c, u, t).Handle(SolicitudOtraEmpresa() with { DesdePrimerAcceso = true }, default));

    private Task<Result> ContinuarAsync(Guid usuario) => EjecutarAsync(_otroTec.Id, usuario, (c, u, t) =>
        new ContinuarSinAutorizarLecturaCommandHandler(new ConsentimientoLecturaRepository(c), u, TimeProvider.System, c, new PuertaQuePermite(),
                new SinSesionPrivilegiada(), new ActorDelUsuario(u), new TenantActualAmbiental { TenantId = t }, Cuentas(c, t), c,
                new TransaccionDeComando(c), c, new DisponibilidadAutorizacionUnica("Development", () => "true", () => null))
            .Handle(new(TextoAutorizacionUnica.Vigente.Version, new EmpresaAutorizanteTec(EmpresaOtroTec, "B10380236", _empresaOtroTec)), default));

    private async Task<PrimerAccesoTecDto?> VentanaAsync(Guid tenant, Guid usuario)
    {
        await using var c = Contexto(tenant, usuario);
        var u = Usuario(tenant, usuario);
        return await new ObtenerPrimerAccesoTecQueryHandler(c, c, u, new PuertaQuePermite(), new SinSesionPrivilegiada(), new ActorDelUsuario(u),
                new TenantActualAmbiental { TenantId = tenant }, Cuentas(c, tenant),
                new DisponibilidadAutorizacionUnica("Development", () => "true", () => null))
            .Handle(new ObtenerPrimerAccesoTecQuery(), default);
    }

    private static string SqlContinuar(Guid tenant, Guid usuario, string? version = null) => $"""
        INSERT INTO public."ContinuacionesSinAutorizacion" ("Id", "TenantId", "ContinuadoPorUsuarioId", "ContinuadoEnUtc", "VersionTexto")
        VALUES ('{Guid.NewGuid()}', '{tenant}', '{usuario}', now(), '{version ?? TextoAutorizacionUnica.Vigente.Version}')
        """;

    private async Task<long> ContinuacionesAsync(Guid tenant)
    {
        await using var conexion = new NpgsqlConnection(_cadena);
        await conexion.OpenAsync();
        await using var comando = new NpgsqlCommand($"""SELECT count(*) FROM public."ContinuacionesSinAutorizacion" WHERE "TenantId" = '{tenant}'""", conexion);
        return (long)(await comando.ExecuteScalarAsync())!;
    }

    /// <summary>Lo auditado sobre la autorización única y su constancia.</summary>
    private async Task<List<(string Tipo, Guid? ActorReal, string Despues)>> AuditoriaAsync(Guid tenant)
    {
        await using var conexion = new NpgsqlConnection(_cadena);
        await conexion.OpenAsync();
        await using var comando = new NpgsqlCommand($"""
            SELECT "EntidadTipo", "ActorRealUsuarioId", "DatosDespues" FROM public."RegistrosAuditoria"
             WHERE "TenantId" = '{tenant}' AND "EntidadTipo" IN ('{nameof(ContinuacionSinAutorizacion)}', '{nameof(ConsentimientoLecturaDocumental)}')
            """, conexion);
        await using var lector = await comando.ExecuteReaderAsync();
        var filas = new List<(string, Guid?, string)>();
        while (await lector.ReadAsync())
            filas.Add((lector.GetString(0), lector.IsDBNull(1) ? null : lector.GetGuid(1), lector.IsDBNull(2) ? string.Empty : lector.GetString(2)));
        return filas;
    }

    /// <summary>Espera a que la respuesta esté de verdad parada en un candado consultivo; si termina antes, no lo tomaba.</summary>
    private async Task EsperarAlguienEnElCandadoAsync(Task<Result> respuesta)
    {
        await using var conexion = new NpgsqlConnection(_cadena);
        await conexion.OpenAsync();
        for (var intento = 0; intento < 300; intento++)
        {
            respuesta.IsCompleted.Should().BeFalse("con el candado tomado por otra transacción tiene que esperar");
            await using var comando = new NpgsqlCommand("""
                SELECT count(*) FROM pg_locks l JOIN pg_database d ON d.oid = l.database
                 WHERE d.datname = current_database() AND l.locktype = 'advisory' AND NOT l.granted
                """, conexion);
            if ((long)(await comando.ExecuteScalarAsync())! > 0)
                return;
            await Task.Delay(100);
        }

        throw new TimeoutException("La respuesta no llegó a esperar por el candado.");
    }

    private async Task SqlPropietarioAsync(string sql)
    {
        await using var conexion = new NpgsqlConnection(_cadena);
        await conexion.OpenAsync();
        await SqlAsync(conexion, sql);
    }

    private static async Task SqlAsync(NpgsqlConnection conexion, string sql)
    {
        await using var comando = new NpgsqlCommand(sql, conexion);
        await comando.ExecuteNonQueryAsync();
    }

    private sealed class SinSesionPrivilegiada : ISesionPrivilegiadaActual
    {
        public Task<SesionPrivilegiadaActiva?> ObtenerAsync(CancellationToken cancellationToken = default) => Task.FromResult<SesionPrivilegiadaActiva?>(null);
        public Task<SesionPrivilegiadaActiva?> RevalidarAsync(CancellationToken cancellationToken = default) => Task.FromResult<SesionPrivilegiadaActiva?>(null);
    }

    /// <summary>El Actor real es la propia cuenta, sin impersonación.</summary>
    private sealed class ActorDelUsuario(ICurrentUserService usuario) : IActorAuditoria
    {
        public async Task<ActorAuditoria> ObtenerAsync() => ActorAuditoria.Normal(await usuario.ObtenerUsuarioActualIdAsync());
        public ActorAuditoria? ObtenerSiYaEstaResuelto() => null;
    }
}
