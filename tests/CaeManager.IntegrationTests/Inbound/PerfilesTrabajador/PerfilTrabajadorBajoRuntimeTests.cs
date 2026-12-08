using System.Text.Json;
using CaeManager.Application.Common;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.PerfilesTrabajador.Commands.DeclararPerfilTrabajador;
using CaeManager.Domain.Common;
using CaeManager.Domain.Empresas;
using CaeManager.Domain.Inbound.CatalogoBase;
using CaeManager.Domain.Inbound.PerfilesTrabajador;
using CaeManager.Domain.Tenants;
using CaeManager.Domain.Trabajadores;
using CaeManager.Infrastructure.Auditing;
using CaeManager.Infrastructure.Autorizacion;
using CaeManager.Infrastructure.Identity;
using CaeManager.Infrastructure.Inbound.Persistence;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using CaeManager.Infrastructure.Persistence.Interceptors;
using FluentAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Xunit;

namespace CaeManager.IntegrationTests.Inbound.PerfilesTrabajador;

public class PerfilTrabajadorBajoRuntimeTests : IAsyncLifetime
{
    private const string Convenio = "01234567890123";
    private readonly string _cadena = BaseDatosPostgresDePruebas.CadenaConexionUnica();
    private readonly Tenant _tec = new("Tenant TEC");
    private readonly Tenant _otro = new("Otro Tenant");
    private readonly Guid _usuarioTec = Guid.NewGuid();
    private readonly Guid _usuarioOtro = Guid.NewGuid();
    private Guid _trabajador;

    public async Task InitializeAsync()
    {
        await using var contexto = Contexto(_tec.Id);
        await contexto.Database.MigrateAsync();
        contexto.Tenants.AddRange(_tec, _otro);

        var administrador = await contexto.Roles.Where(r => r.Name == Roles.Administrador).Select(r => r.Id).SingleAsync();
        Cuenta(contexto, _usuarioTec, _tec.Id, administrador);
        Cuenta(contexto, _usuarioOtro, _otro.Id, administrador);
        var empresa = new Empresa("Empresa contratista", "B10380194");
        contexto.Empresas.Add(empresa);
        var actividadRetirada = new ActividadCatalogo("actividad-retirada", "Actividad retirada");
        actividadRetirada.Retirar();
        contexto.CatalogoActividades.AddRange(new ActividadCatalogo("soldadura", "Soldadura"), actividadRetirada);
        var retirado = RiesgoCatalogo.Nuevo("riesgo-retirado", "Riesgo retirado");
        retirado.Retirar();
        contexto.CatalogoRiesgos.AddRange(RiesgoCatalogo.Nuevo("polvo", "Polvo"), retirado);
        await contexto.SaveChangesAsync();

        var trabajador = Trabajador.DeEmpresa(empresa.Id, "Ana", "Pérez", "12345678Z");
        contexto.Trabajadores.Add(trabajador);
        await contexto.SaveChangesAsync();
        _trabajador = trabajador.Id;
    }

    public Task DisposeAsync() => BaseDatosPostgresDePruebas.EliminarAsync(_cadena);

    [Fact]
    public async Task La_tabla_habilita_y_fuerza_RLS_con_USING_y_WITH_CHECK()
    {
        await using var conexion = new NpgsqlConnection(_cadena);
        await conexion.OpenAsync();
        await using var orden = new NpgsqlCommand(
            """
            SELECT c.relrowsecurity, c.relforcerowsecurity, p.polname, p.polqual IS NOT NULL, p.polwithcheck IS NOT NULL
            FROM pg_class c JOIN pg_policy p ON p.polrelid = c.oid
            WHERE c.oid = 'public."PerfilesTrabajador"'::regclass
            """, conexion);
        await using var lector = await orden.ExecuteReaderAsync();

        (await lector.ReadAsync()).Should().BeTrue();
        lector.GetBoolean(0).Should().BeTrue();
        lector.GetBoolean(1).Should().BeTrue();
        lector.GetString(2).Should().Be("aislamiento_tenant");
        lector.GetBoolean(3).Should().BeTrue();
        lector.GetBoolean(4).Should().BeTrue();
        (await lector.ReadAsync()).Should().BeFalse();
    }

    [Fact]
    public async Task Los_privilegios_de_tabla_y_columna_son_exactos_por_rol()
    {
        await using var contexto = Contexto(_tec.Id);
        var privilegios = await contexto.Database.SqlQueryRaw<string>("""
                SELECT COALESCE(r.rolname, 'PUBLIC') || ':' || a.privilege_type
                       || CASE WHEN a.is_grantable THEN ':GRANT' ELSE '' END AS "Value"
                  FROM pg_class c CROSS JOIN LATERAL aclexplode(c.relacl) a LEFT JOIN pg_roles r ON r.oid = a.grantee
                 WHERE c.oid = 'public."PerfilesTrabajador"'::regclass AND a.grantee <> c.relowner
                UNION ALL
                SELECT COALESCE(r.rolname, 'PUBLIC') || ':' || a.privilege_type || ':' || att.attname
                       || CASE WHEN a.is_grantable THEN ':GRANT' ELSE '' END
                  FROM pg_attribute att JOIN pg_class c ON c.oid = att.attrelid
                       CROSS JOIN LATERAL aclexplode(att.attacl) a LEFT JOIN pg_roles r ON r.oid = a.grantee
                 WHERE att.attrelid = 'public."PerfilesTrabajador"'::regclass AND a.grantee <> c.relowner
                """).ToListAsync();

        privilegios.Should().BeEquivalentTo(
            "cae_app_runtime:SELECT", "cae_app_runtime:INSERT", "cae_app_runtime:DELETE", "cae_app_soporte:SELECT",
            "cae_app_runtime:UPDATE:CodigoConvenio", "cae_app_runtime:UPDATE:CodigoPuesto",
            "cae_app_runtime:UPDATE:CodigosActividades", "cae_app_runtime:UPDATE:CodigosRiesgos", "cae_app_runtime:UPDATE:Version");
    }

    [Fact]
    public async Task El_otro_Tenant_no_lee_ni_actualiza_el_perfil_ni_inserta_en_el_Tenant_TEC()
    {
        var perfil = await GuardarPerfilAsync();
        await using var otro = Contexto(_otro.Id, _usuarioOtro);

        (await otro.PerfilesTrabajador.IgnoreQueryFilters().AnyAsync()).Should().BeFalse();
        (await otro.Database.ExecuteSqlInterpolatedAsync(
            $"""UPDATE "PerfilesTrabajador" SET "CodigoPuesto" = 'soldador' WHERE "Id" = {perfil}"""))
            .Should().Be(0);
        (await FluentActions.Awaiting(() => InsertarAsync(otro, _tec.Id, Convenio)).Should().ThrowAsync<PostgresException>())
            .Which.SqlState.Should().Be(PostgresErrorCodes.InsufficientPrivilege);

        await using var tec = Contexto(_tec.Id, _usuarioTec);
        var propio = await tec.PerfilesTrabajador.IgnoreQueryFilters().SingleAsync();
        propio.Id.Should().Be(perfil);
        propio.CodigoPuesto.Should().Be("montador");
    }

    [Fact]
    public async Task Una_fila_del_otro_Tenant_no_puede_apuntar_al_Trabajador_del_Tenant_TEC()
    {
        await using var otro = Contexto(_otro.Id, _usuarioOtro);

        (await FluentActions.Awaiting(() => InsertarAsync(otro, _otro.Id, Convenio)).Should().ThrowAsync<PostgresException>())
            .Which.SqlState.Should().Be(PostgresErrorCodes.ForeignKeyViolation);
    }

    [Fact]
    public async Task El_perfil_restringe_el_borrado_fisico_del_Trabajador()
    {
        await GuardarPerfilAsync();
        await using var contexto = Contexto(_tec.Id);

        var borrar = () => contexto.Trabajadores.Where(t => t.Id == _trabajador).ExecuteDeleteAsync();
        var excepcion = (await borrar.Should().ThrowAsync<PostgresException>()).Which;

        // ON DELETE RESTRICT se comprueba al momento y PostgreSQL lo señala como restrict_violation (23001), no como 23503.
        excepcion.SqlState.Should().Be(PostgresErrorCodes.RestrictViolation);
        excepcion.ConstraintName.Should().Be("FK_PerfilesTrabajador_Trabajadores_TenantId_TrabajadorId");
    }

    [Fact]
    public async Task La_base_admite_una_sola_version_por_Trabajador_y_dia_y_un_alta_sin_dia_vale_desde_hoy()
    {
        // El alta sin VigenteDesde es la de la ranura anterior del relevo: el valor por defecto le da hoy, y choca con la de hoy.
        await GuardarPerfilAsync();
        await using var tec = Contexto(_tec.Id, _usuarioTec);

        (await FluentActions.Awaiting(() => InsertarAsync(tec, _tec.Id, Convenio)).Should().ThrowAsync<PostgresException>())
            .Which.SqlState.Should().Be(PostgresErrorCodes.UniqueViolation);
    }

    [Fact]
    public async Task La_base_no_deja_cambiar_una_version_ya_empezada_y_si_la_de_manana()
    {
        // D-1 en la base: la ranura anterior del relevo actualiza la fila en sitio; si es la vigente, se para.
        await GuardarPerfilAsync();
        await using (var cambio = Contexto(_tec.Id, _usuarioTec))
        {
            var hoy = await cambio.PerfilesTrabajador.AsNoTracking().SingleAsync();
            (await Handler(cambio).Handle(Solicitud() with { CodigoPuesto = "soldador", Version = hoy.Version }, CancellationToken.None))
                .EsExitoso.Should().BeTrue();
        }

        await using var tec = Contexto(_tec.Id, _usuarioTec);
        var deHoy = DiaDeNegocio.Hoy();
        var excepcion = ErrorDePostgres((await FluentActions.Awaiting(() => tec.PerfilesTrabajador
                .Where(p => p.TrabajadorId == _trabajador && p.VigenteDesde == deHoy)
                .ExecuteUpdateAsync(p => p.SetProperty(perfil => perfil.CodigoPuesto, "gruista")))
            .Should().ThrowAsync<Exception>()).Which);
        excepcion.SqlState.Should().Be(PostgresErrorCodes.CheckViolation);
        excepcion.ConstraintName.Should().Be("TR_PerfilesTrabajador_VersionEmpezadaNoCambia");

        (await tec.PerfilesTrabajador.Where(p => p.TrabajadorId == _trabajador && p.VigenteDesde > deHoy)
                .ExecuteUpdateAsync(p => p.SetProperty(perfil => perfil.CodigoPuesto, "gruista")))
            .Should().Be(1, "la de mañana aún no ha empezado");
        (await tec.PerfilesTrabajador.AsNoTracking().OrderBy(p => p.VigenteDesde).Select(p => p.CodigoPuesto).ToListAsync())
            .Should().Equal("montador", "gruista");
    }

    [Theory]
    [InlineData("0123456789012")]
    [InlineData("0123456789012A")]
    [InlineData("")]
    public async Task El_CHECK_rechaza_un_convenio_invalido_al_escribir_sin_el_dominio(string codigo)
    {
        await using var tec = Contexto(_tec.Id, _usuarioTec);

        var excepcion = (await FluentActions.Awaiting(() => InsertarAsync(tec, _tec.Id, codigo))
            .Should().ThrowAsync<PostgresException>()).Which;
        excepcion.SqlState.Should().Be(PostgresErrorCodes.CheckViolation);
        excepcion.ConstraintName.Should().Be("CK_PerfilesTrabajador_CodigoConvenio");
    }

    [Theory]
    [InlineData("actividad-retirada")]
    [InlineData("actividad-inexistente")]
    public async Task El_Command_rechaza_actividades_retiradas_o_ausentes_del_catalogo_global(string actividad)
    {
        await using var tec = Contexto(_tec.Id, _usuarioTec);
        var resultado = await Handler(tec).Handle(Solicitud() with { CodigosActividades = [actividad] }, CancellationToken.None);

        resultado.Error.Should().Be(DeclararPerfilTrabajadorErrores.ActividadNoActiva);
        (await tec.PerfilesTrabajador.AnyAsync()).Should().BeFalse();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task El_disparador_rechaza_insertar_o_actualizar_el_perfil_de_un_Trabajador_anonimizado(bool actualizar)
    {
        // El UPDATE va sobre la versión de mañana, que el disparador de D-1 deja cambiar: así solo puede pararlo el de anonimización.
        var deHoy = DiaDeNegocio.Hoy();
        if (actualizar)
        {
            await GuardarPerfilAsync();
            await using var cambio = Contexto(_tec.Id, _usuarioTec);
            var vigente = await cambio.PerfilesTrabajador.AsNoTracking().SingleAsync();
            (await Handler(cambio).Handle(Solicitud() with { CodigoPuesto = "electricista", Version = vigente.Version }, CancellationToken.None))
                .EsExitoso.Should().BeTrue();
        }

        await using var tec = Contexto(_tec.Id, _usuarioTec);

        Func<Task<int>> escribir = actualizar
            ? () => tec.PerfilesTrabajador.Where(p => p.TrabajadorId == _trabajador && p.VigenteDesde > deHoy)
                .ExecuteUpdateAsync(p => p.SetProperty(perfil => perfil.CodigoPuesto, "soldador"))
            : () => InsertarAsync(tec, _tec.Id, Convenio);

        await using (var siembra = Contexto(_tec.Id))
        {
            await using var anonimizar = await siembra.Database.BeginTransactionAsync();
            await AnonimizarTrabajadorAsync(siembra);

            // El bloqueo se comprueba antes del commit con un tiempo de espera acotado por PostgreSQL.
            await using (var intento = await tec.Database.BeginTransactionAsync())
            {
                await tec.Database.ExecuteSqlRawAsync("SET LOCAL lock_timeout = '300ms'");
                var espera = ErrorDePostgres((await escribir.Should().ThrowAsync<Exception>()).Which);
                espera.SqlState.Should().Be(PostgresErrorCodes.LockNotAvailable);
                await intento.RollbackAsync();
            }

            await anonimizar.CommitAsync();
        }

        var excepcion = ErrorDePostgres((await escribir.Should().ThrowAsync<Exception>()).Which);
        excepcion.SqlState.Should().Be(PostgresErrorCodes.CheckViolation);
        excepcion.ConstraintName.Should().Be("TR_PerfilesTrabajador_TrabajadorNoAnonimizado");
    }

    // ExecuteUpdateAsync envuelve el error de PostgreSQL en una InvalidOperationException; el INSERT lo lanza tal cual.
    private static PostgresException ErrorDePostgres(Exception excepcion)
    {
        for (var actual = excepcion; actual is not null; actual = actual.InnerException)
        {
            if (actual is PostgresException postgres)
                return postgres;
        }

        throw new InvalidOperationException("Se esperaba un error de PostgreSQL", excepcion);
    }

    [Fact]
    public async Task El_repositorio_excluye_al_Trabajador_anonimizado_aunque_siga_visible_en_su_Tenant()
    {
        await using var tec = Contexto(_tec.Id, _usuarioTec);
        var repositorio = new PerfilTrabajadorRepository(tec);
        (await repositorio.ExisteTrabajadorDelTenantAsync(_trabajador, CancellationToken.None)).Should().BeTrue();

        await using (var siembra = Contexto(_tec.Id))
            await AnonimizarTrabajadorAsync(siembra);

        (await tec.Trabajadores.AnyAsync(t => t.Id == _trabajador && t.AnonimizadoEnUtc != null)).Should().BeTrue();
        (await repositorio.ExisteTrabajadorDelTenantAsync(_trabajador, CancellationToken.None)).Should().BeFalse();
    }

    [Theory]
    [InlineData("riesgo-retirado")]
    [InlineData("riesgo-inexistente")]
    public async Task El_Command_rechaza_riesgos_retirados_o_ausentes_del_catalogo_global(string riesgo)
    {
        await using var tec = Contexto(_tec.Id, _usuarioTec);
        var resultado = await Handler(tec).Handle(Solicitud() with { CodigosRiesgos = [riesgo] }, CancellationToken.None);

        resultado.Error.Should().Be(DeclararPerfilTrabajadorErrores.RiesgoNoActivo);
        (await tec.PerfilesTrabajador.AnyAsync()).Should().BeFalse();
    }

    [Fact]
    public async Task Aplicacion_deja_auditoria_de_alta_y_edicion_en_el_Tenant_propietario_con_el_actor_real()
    {
        var vigente = await GuardarPerfilAsync();
        await using var tec = Contexto(_tec.Id, _usuarioTec);
        var deHoy = await tec.PerfilesTrabajador.AsNoTracking().SingleAsync();
        deHoy.VigenteDesde.Should().Be(DiaDeNegocio.Hoy(), "la primera declaración vale desde hoy");

        // Primer cambio: alta de la versión de mañana. Segundo, el mismo día: la sustituye (Modificado).
        var alta = await Handler(tec).Handle(Solicitud() with { Version = deHoy.Version, CodigoPuesto = "electricista" }, CancellationToken.None);
        alta.EsExitoso.Should().BeTrue();
        var perfil = alta.Valor;
        perfil.Should().NotBe(vigente);
        var anterior = await tec.PerfilesTrabajador.AsNoTracking().SingleAsync(p => p.Id == perfil);
        var resultado = await Handler(tec).Handle(Solicitud() with
        {
            Version = anterior.Version,
            CodigoPuesto = "soldador",
        }, CancellationToken.None);
        resultado.EsExitoso.Should().BeTrue();
        resultado.Valor.Should().Be(perfil);
        var guardado = await tec.PerfilesTrabajador.AsNoTracking().SingleAsync(p => p.Id == perfil);
        guardado.VigenteDesde.Should().Be(DiaDeNegocio.Hoy().AddDays(1));
        guardado.Version.Should().NotBe(anterior.Version);
        guardado.CodigoPuesto.Should().Be("soldador");
        guardado.CodigoConvenio.Should().Be(Convenio);
        guardado.CodigosActividades.Should().Equal("soldadura");
        guardado.CodigosRiesgos.Should().Equal("polvo");
        (await tec.PerfilesTrabajador.AsNoTracking().SingleAsync(p => p.Id == vigente)).Should().BeEquivalentTo(deHoy,
            "D-1: la versión vigente hoy no cambia");

        var registros = await tec.RegistrosAuditoria.Where(r => r.EntidadId == perfil).ToListAsync();
        registros.Select(r => r.Accion).Should().BeEquivalentTo(["Creado", "Modificado"]);
        foreach (var registro in registros)
        {
            registro.EntidadTipo.Should().Be(nameof(PerfilTrabajador));
            registro.TenantId.Should().Be(_tec.Id);
            registro.ActorRealUsuarioId.Should().Be(_usuarioTec);
            using var datos = JsonDocument.Parse(registro.DatosDespues!);
            datos.RootElement.GetProperty("CodigoPuesto").GetString().Should().Be("***");
            if (registro.Accion == "Creado")
            {
                foreach (var propiedad in new[] { "CodigoConvenio", "CodigosActividades", "CodigosRiesgos" })
                    datos.RootElement.GetProperty(propiedad).GetString().Should().Be("***");
            }
        }
    }

    private DeclararPerfilTrabajadorCommand Solicitud() => new(_trabajador, "montador", ["soldadura"], ["polvo"], Convenio);

    private DeclararPerfilTrabajadorCommandHandler Handler(CaeManagerDbContext contexto)
    {
        var usuario = Usuario(_tec.Id, _usuarioTec);
        // La señal real (IN-43b). En este fixture no hay contratos de acceso y el handler registra y sigue si la señal falla,
        // así que aquí no se observa: la emisión la prueba LecturaInboundBajoRuntimeTests.Perfiles.
        return new(new AutorizacionInbound(usuario), usuario, new AlcanceDatosServiceFalso(),
            new PerfilTrabajadorRepository(contexto), contexto,
            new CaeManager.Infrastructure.Inbound.Senales.SenalizadorInboundEnBase(contexto), TimeProvider.System,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<DeclararPerfilTrabajadorCommandHandler>.Instance);
    }

    private async Task AnonimizarTrabajadorAsync(CaeManagerDbContext contexto)
    {
        var trabajador = await contexto.Trabajadores.SingleAsync(t => t.Id == _trabajador);
        trabajador.Anonimizar(DiaDeNegocio.Hoy().ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc));
        await contexto.SaveChangesAsync();
    }

    private async Task<Guid> GuardarPerfilAsync()
    {
        await using var tec = Contexto(_tec.Id, _usuarioTec);
        var alta = await Handler(tec).Handle(Solicitud(), CancellationToken.None);
        alta.EsExitoso.Should().BeTrue();
        return alta.Valor;
    }

    private Task<int> InsertarAsync(CaeManagerDbContext contexto, Guid tenant, string convenio) =>
        contexto.Database.ExecuteSqlInterpolatedAsync(
            $"""
            INSERT INTO "PerfilesTrabajador"
                ("Id", "TenantId", "TrabajadorId", "CodigoPuesto", "CodigoConvenio", "CodigosActividades", "CodigosRiesgos", "Version")
            VALUES ({Guid.NewGuid()}, {tenant}, {_trabajador}, 'montador', {convenio}, ARRAY[]::text[], ARRAY[]::text[], {Guid.NewGuid()})
            """);

    private static CurrentUserServiceFalso Usuario(Guid tenant, Guid usuario) =>
        new(usuario, Roles.Administrador, tenantOrigenId: tenant, papel: PapelActivo.TenantDeOrigen);

    private static void Cuenta(CaeManagerDbContext contexto, Guid id, Guid tenantId, Guid rolId)
    {
        contexto.Users.Add(new ApplicationUser
        {
            Id = id,
            TenantId = tenantId,
            NombreCompleto = "Usuario",
            UserName = $"{id:N}@caemanager.local",
            NormalizedUserName = $"{id:N}@CAEMANAGER.LOCAL",
            SecurityStamp = Guid.NewGuid().ToString(),
            ConcurrencyStamp = Guid.NewGuid().ToString(),
        });
        contexto.UserRoles.Add(new IdentityUserRole<Guid> { UserId = id, RoleId = rolId });
    }

    private CaeManagerDbContext Contexto(Guid tenantId, Guid? usuario = null)
    {
        var tenant = new TenantActualAmbiental { TenantId = tenantId };
        var opciones = new DbContextOptionsBuilder<CaeManagerDbContext>().UseNpgsql(
            usuario is null ? _cadena : BaseDatosPostgresDePruebas.CadenaComoRuntime(_cadena),
            n => n.MigrationsAssembly("CaeManager.Migrations.PostgreSQL"));
        if (usuario is { } id)
        {
            opciones.AddInterceptors(new AuditoriaInterceptor(new ActorFijo(ActorAuditoria.Normal(id))),
                new TenantRlsConnectionInterceptor(tenant, new SinTenantSeleccionado(), Usuario(tenantId, id),
                    BaseDatosPostgresDePruebas.FirmanteContextoRls), new TenantSelladoInterceptor(tenant),
                new ConcurrenciaOptimistaInterceptor());
        }
        else
        {
            opciones.AddInterceptors(new TenantSelladoInterceptor(tenant));
        }
        return new(opciones.Options, new EphemeralDataProtectionProvider(), tenant);
    }

    private sealed class ActorFijo(ActorAuditoria actor) : IActorAuditoria
    {
        public Task<ActorAuditoria> ObtenerAsync() => Task.FromResult(actor);
        public ActorAuditoria? ObtenerSiYaEstaResuelto() => actor;
    }

    private sealed class SinTenantSeleccionado : IClienteActivoSeleccionado
    {
        public Guid? TenantIdSeleccionado => null;
        public Guid? AsignacionOperacionIdSeleccionada => null;
        public Guid? SesionPrivilegiadaIdSeleccionada => null;
    }
}
