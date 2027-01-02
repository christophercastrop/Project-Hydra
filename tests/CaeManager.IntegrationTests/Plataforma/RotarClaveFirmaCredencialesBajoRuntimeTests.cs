using CaeManager.Application.Common;
using CaeManager.Application.Inbound.CredencialesAcceso;
using CaeManager.Application.Inbound.CredencialesAcceso.Commands.RotarClaveFirmaCredenciales;
using CaeManager.Application.Plataforma;
using CaeManager.Domain.Common;
using CaeManager.Domain.Plataforma;
using CaeManager.Domain.Tenants;
using CaeManager.Infrastructure.Identity;
using CaeManager.Infrastructure.Inbound;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using CaeManager.Infrastructure.Persistence.Interceptors;
using CaeManager.Infrastructure.Plataforma;
using FluentAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;
using Xunit;

namespace CaeManager.IntegrationTests.Plataforma;

/// <summary>
/// O0-2, <b>como <c>cae_app_runtime</c></b> con el interceptor de sesión RLS real: el Command de rotación de la clave de
/// firma de credenciales, con su autorización, su escritor, su transacción y el llavero reales, deja en
/// <c>RegistrosAuditoriaPlataforma</c> una fila a nombre de la identidad efectiva del contexto firmado, y rota el llavero.
/// Si la base niega el alta (aquí, saltándose a propósito la barrera de Application con una autorización falsa), no se
/// rota nada: el llavero queda byte a byte como estaba.
/// </summary>
public class RotarClaveFirmaCredencialesBajoRuntimeTests : IAsyncLifetime
{
    private static readonly Guid CentroId = Guid.Parse("aaaaaaaa-0000-0000-0000-000000000001");
    private readonly DateOnly _fechaMaxima = DiaDeNegocio.Hoy().AddYears(1);

    private readonly string _cadenaConexion = BaseDatosPostgresDePruebas.CadenaConexionUnica();
    private readonly string _directorio = Path.Combine(Path.GetTempPath(), "llavero-o02-" + Guid.NewGuid().ToString("N"));
    private readonly IDataProtectionProvider _proteccion = new EphemeralDataProtectionProvider();
    private readonly Guid _actorGlobal = Guid.NewGuid();
    private readonly Guid _actorAcotado = Guid.NewGuid();
    private Guid _tenantPlataforma;

    private string Fichero => Path.Combine(_directorio, "llavero-credencial-acceso.json");

    public async Task InitializeAsync()
    {
        await using var propietario = CrearPropietario();
        await propietario.Database.MigrateAsync();

        var tenant = new Tenant("Tenant de plataforma de la prueba");
        propietario.Tenants.Add(tenant);
        var ahora = DateTime.UtcNow;
        propietario.ConcesionesPrivilegio.AddRange(
            ConcesionPrivilegio.Global(_actorGlobal, ahora.AddMinutes(-10), ahora.AddHours(4)),
            ConcesionPrivilegio.SobreTenants(_actorAcotado, CapacidadPrivilegio.AdminPlataforma, [tenant.Id],
                vigenciaDesde: ahora.AddMinutes(-10), vigenciaHasta: ahora.AddHours(4)));
        await propietario.SaveChangesAsync();
        _tenantPlataforma = tenant.Id;
    }

    public async Task DisposeAsync()
    {
        if (Directory.Exists(_directorio))
            Directory.Delete(_directorio, recursive: true);
        await BaseDatosPostgresDePruebas.EliminarAsync(_cadenaConexion);
    }

    // Mutación I04: repetir el cuerpo tras el COMMIT, que vuelve a insertar la auditoría con otro Id.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task La_rotacion_confirmada_con_respuesta_perdida_conserva_el_kid_y_una_sola_fila(bool emergencia)
    {
        var firmante = CrearFirmante();
        var token = firmante.Firmar(new CredencialParaFirmar(Guid.NewGuid(), 1,
            [new CentroConFechaMaxima(CentroId, _fechaMaxima)])).Single();
        var anterior = firmante.ClavesPublicasVigentes().Single().Kid;
        string? confirmado = null;
        var perdida = new PerdidaDeRespuestaDelCommit(() =>
        {
            confirmado = firmante.ClavesPublicasVigentes().Single(c => c.Activa).Kid;
            return Task.CompletedTask;
        });
        await using var runtime = CrearRuntime(_actorGlobal, perdida);

        var resultado = await Handler(runtime, _actorGlobal, firmante, new AutorizacionAdminPlataformaPorConcesion(runtime))
            .Handle(new RotarClaveFirmaCredencialesCommand(emergencia, "Rotación con reintento", new(anterior)), default);

        perdida.Provocada.Should().BeTrue();
        resultado.EsExitoso.Should().BeTrue();
        confirmado.Should().NotBeNull().And.NotBe(anterior);
        firmante.ClavesPublicasVigentes().Single(c => c.Activa).Kid.Should().Be(confirmado);
        (firmante.Verificar(token) is null).Should().Be(emergencia);
        var fila = await FilaUnicaAsync();
        fila.ActorUsuarioId.Should().Be(_actorGlobal);
        fila.Detalle.Should().Contain($"kid nuevo {confirmado}");
        fila.Accion.Should().Be(emergencia
            ? AccionAuditoriaPlataforma.RotacionEmergenciaClaveFirmaCredenciales
            : AccionAuditoriaPlataforma.RotacionClaveFirmaCredenciales);
    }

    [Fact]
    public async Task La_rotacion_ordinaria_deja_la_fila_a_nombre_del_actor_real_y_la_clave_anterior_sigue_verificando()
    {
        var firmante = CrearFirmante();
        var token = firmante.Firmar(new CredencialParaFirmar(Guid.NewGuid(), 1, [new CentroConFechaMaxima(CentroId, _fechaMaxima)])).Single();
        var kidAnterior = firmante.ClavesPublicasVigentes().Single().Kid;

        await using (var runtime = CrearRuntime(_actorGlobal))
        {
            (await runtime.Database.SqlQueryRaw<string>("SELECT current_user::text AS \"Value\"").SingleAsync()).Should().Be(
                "cae_app_runtime", "control del instrumento: fuera de una Sesión Privilegiada la conexión es la del runtime");

            var resultado = await Handler(runtime, _actorGlobal, firmante, new AutorizacionAdminPlataformaPorConcesion(runtime))
                .Handle(new RotarClaveFirmaCredencialesCommand(false, "Rotación anual", new(kidAnterior)), default);

            resultado.EsExitoso.Should().BeTrue(resultado.Error.Mensaje);
        }

        var activa = firmante.ClavesPublicasVigentes().Single(c => c.Activa).Kid;
        activa.Should().NotBe(kidAnterior);
        firmante.Verificar(token).Should().NotBeNull("la clave retirada verifica hasta 30 días después de su última fecha máxima");

        var fila = await FilaUnicaAsync();
        fila.ActorUsuarioId.Should().Be(_actorGlobal, "la base solo admite la fila a nombre de app_ctx_usuario_id()");
        fila.Accion.Should().Be(AccionAuditoriaPlataforma.RotacionClaveFirmaCredenciales);
        fila.Motivo.Should().Be("Rotación anual");
        fila.SegundoFactorVerificado.Should().BeTrue();
        fila.TenantObjetivoId.Should().BeNull();
        fila.Detalle.Should().Contain($"kid nuevo {activa}", "la fila nombra la clave que dejó activa").And.Contain(kidAnterior);
    }

    [Fact]
    public async Task La_rotacion_de_emergencia_deja_su_fila_y_lo_emitido_deja_de_verificar_al_momento()
    {
        var firmante = CrearFirmante();
        var credencial = new CredencialParaFirmar(Guid.NewGuid(), 1, [new CentroConFechaMaxima(CentroId, _fechaMaxima)]);
        var token = firmante.Firmar(credencial).Single();
        firmante.Verificar(token).Should().NotBeNull();
        var observada = new ClaveCarnesObservada(firmante.ClavesPublicasVigentes().Single().Kid);
        var emergencia = new RotarClaveFirmaCredencialesCommand(true, "Clave comprometida", observada);

        await using (var runtime = CrearRuntime(_actorGlobal))
        {
            var resultado = await Handler(runtime, _actorGlobal, firmante, new AutorizacionAdminPlataformaPorConcesion(runtime))
                .Handle(emergencia, default);

            resultado.EsExitoso.Should().BeTrue(resultado.Error.Mensaje);
        }

        firmante.Verificar(token).Should().BeNull();
        var activa = firmante.ClavesPublicasVigentes().Should().ContainSingle().Subject.Kid;
        var fila = await FilaUnicaAsync();
        fila.Accion.Should().Be(AccionAuditoriaPlataforma.RotacionEmergenciaClaveFirmaCredenciales);
        fila.ActorUsuarioId.Should().Be(_actorGlobal);
        fila.Motivo.Should().Be("Clave comprometida");
        fila.SegundoFactorVerificado.Should().BeTrue();
        fila.TenantObjetivoId.Should().BeNull();
        fila.Detalle.Should().Contain($"kid nuevo {activa}");

        // Tras volver a abrir el llavero aislado, la misma credencial permite descargar otro carné.
        var recargado = CrearFirmante();
        recargado.Verificar(token).Should().BeNull();
        var nuevo = recargado.Firmar(credencial).Single();
        var verificado = recargado.Verificar(nuevo);
        verificado.Should().NotBeNull();
        verificado!.Kid.Should().Be(activa);
        verificado.CredencialId.Should().Be(credencial.CredencialId);
        firmante.Verificar(nuevo).Should().NotBeNull();
        recargado.Verificar(token).Should().BeNull();

        // Otra sesión conservaba la confirmación anterior. Se vuelve a enviar como una transacción nueva.
        await using var otra = CrearRuntime(_actorGlobal);
        var consulta = Consulta(otra, _actorGlobal);
        var estado = await consulta.ConsultarAsync();
        estado.Should().NotBeNull();
        estado!.Activa.Should().Be(new ClaveCarnesObservada(activa));
        estado.CreadaUtc.Should().NotBeNull();
        estado.Ultima.Should().Be(new RotacionCarnesAuditada(_actorGlobal, fila.FechaUtc, true, activa));
        var antes = await File.ReadAllBytesAsync(Fichero);
        var repetida = await Handler(otra, _actorGlobal, recargado, new AutorizacionAdminPlataformaPorConcesion(otra))
            .Handle(emergencia, default);

        repetida.Error.Should().Be(ErroresRotacionClaveFirma.ClaveCambiada);
        (await File.ReadAllBytesAsync(Fichero)).Should().Equal(antes);
        CrearFirmante().Verificar(nuevo).Should().NotBeNull();
        (await FilaUnicaAsync()).Id.Should().Be(fila.Id);

        // Una carpeta en lugar de un fichero impide leer los bytes incluso con permisos elevados.
        var sinFicheroLegible = await Consulta(otra, _actorGlobal, ruta: _directorio).ConsultarAsync();
        sinFicheroLegible.Should().Be(new EstadoRotacionCarnes(null, null, estado.Ultima));

        await using var limitada = CrearRuntime(_actorAcotado);
        (await Consulta(limitada, _actorAcotado).ConsultarAsync()).Should().BeNull();
        (await Consulta(otra, _actorGlobal, dobleFactor: false).ConsultarAsync()).Should().BeNull();
    }

    [Theory]
    [InlineData("kid nuevo nombre privado; retirado k1")]
    [InlineData("kid viejo 0123abcd; retirado k1")]
    [InlineData("kid nuevo 0123abcd")]
    public async Task Una_rotacion_con_detalle_no_reconocido_se_muestra_sin_publicar_el_identificador(string detalle)
    {
        await using (var propietario = CrearPropietario())
        {
            propietario.RegistrosAuditoriaPlataforma.Add(RegistroAuditoriaPlataforma.Registrar(
                _actorGlobal, AccionAuditoriaPlataforma.RotacionClaveFirmaCredenciales, "Rotación anual",
                segundoFactorVerificado: true, DateTime.UtcNow, detalle: detalle));
            await propietario.SaveChangesAsync();
        }

        await using var runtime = CrearRuntime(_actorGlobal);
        var estado = await Consulta(runtime, _actorGlobal).ConsultarAsync();

        estado!.Ultima.Should().NotBeNull();
        estado.Ultima!.Kid.Should().BeNull();
    }

    private ConsultaRotacionCarnes Consulta(CaeManagerDbContext runtime, Guid actor, bool dobleFactor = true, string? ruta = null) =>
        new(new CurrentUserServiceFalso(actor, Roles.Administrador, tenantOrigenId: _tenantPlataforma,
                tieneDobleFactorActivo: dobleFactor),
            new SinSesionPrivilegiada(), new AutorizacionAdminPlataformaPorConcesion(runtime),
            new PuertaAccesoDatos(), runtime, new LlaveroCredencialAcceso(ruta ?? Fichero, _proteccion));

    [Fact]
    public async Task Con_la_concesion_acotada_ni_la_aplicacion_ni_la_base_dejan_rotar()
    {
        var firmante = CrearFirmante();
        firmante.Firmar(new CredencialParaFirmar(Guid.NewGuid(), 1, [new CentroConFechaMaxima(CentroId, _fechaMaxima)]));
        var antes = await File.ReadAllBytesAsync(Fichero);
        var observada = new ClaveCarnesObservada(firmante.ClavesPublicasVigentes().Single().Kid);

        await using (var runtime = CrearRuntime(_actorAcotado))
        {
            // Barrera de Application con la autorización real.
            var resultado = await Handler(runtime, _actorAcotado, firmante, new AutorizacionAdminPlataformaPorConcesion(runtime))
                .Handle(new RotarClaveFirmaCredencialesCommand(true, "Clave comprometida", observada), default);
            resultado.Error.Should().Be(ErroresRotacionClaveFirma.SoloActorDePlataforma);

            // Barrera de la base: una autorización que miente deja pasar al handler, y la RLS lo para antes de rotar.
            var intento = () => Handler(runtime, _actorAcotado, firmante, new AutorizacionQueSiempreDiceGlobal())
                .Handle(new RotarClaveFirmaCredencialesCommand(true, "Clave comprometida", observada), default);
            (await intento.Should().ThrowAsync<DbUpdateException>()).Which.InnerException.Should().BeOfType<PostgresException>()
                .Which.SqlState.Should().Be("42501", "la política de alta exige AdminPlataforma global sobre la identidad del contexto firmado");
        }

        (await File.ReadAllBytesAsync(Fichero)).Should().Equal(antes, "sin la fila de auditoría no se rota nada");
        await using var propietario = CrearPropietario();
        (await propietario.RegistrosAuditoriaPlataforma.CountAsync()).Should().Be(0);
    }

    /// <summary>El mismo usuario que firma el contexto RLS de <paramref name="runtime"/>.</summary>
    private RotarClaveFirmaCredencialesCommandHandler Handler(
        CaeManagerDbContext runtime, Guid usuarioId, FirmanteCredencialAcceso firmante, IAutorizacionAdminPlataforma autorizacion) =>
        new(new CurrentUserServiceFalso(usuarioId, Roles.Administrador, tenantOrigenId: _tenantPlataforma),
            new SinSesionPrivilegiada(), autorizacion, firmante, firmante, new PlataformaWriter(runtime), runtime,
            new TransaccionDeComando(runtime), TimeProvider.System,
            NullLogger<RotarClaveFirmaCredencialesCommandHandler>.Instance);

    private FirmanteCredencialAcceso CrearFirmante() =>
        new(new LlaveroCredencialAcceso(Fichero, _proteccion), Options.Create(new OpcionesFirmaCredencialAcceso()));

    private async Task<RegistroAuditoriaPlataforma> FilaUnicaAsync()
    {
        await using var propietario = CrearPropietario();
        return await propietario.RegistrosAuditoriaPlataforma.AsNoTracking().SingleAsync();
    }

    private CaeManagerDbContext CrearPropietario()
    {
        var tenant = new TenantActualAmbiental { TenantId = _tenantPlataforma == Guid.Empty ? null : _tenantPlataforma };
        var opciones = new DbContextOptionsBuilder<CaeManagerDbContext>()
            .UseNpgsql(_cadenaConexion, npgsql => npgsql.MigrationsAssembly("CaeManager.Migrations.PostgreSQL"))
            .Options;
        return new CaeManagerDbContext(opciones, new EphemeralDataProtectionProvider(), tenant);
    }

    private CaeManagerDbContext CrearRuntime(Guid usuarioId, PerdidaDeRespuestaDelCommit? perdida = null)
    {
        var tenant = new TenantFijo(_tenantPlataforma);
        var opciones = new DbContextOptionsBuilder<CaeManagerDbContext>()
            .UseNpgsql(BaseDatosPostgresDePruebas.CadenaComoRuntime(_cadenaConexion), n =>
            {
                if (perdida is not null) n.EnableRetryOnFailure();
            })
            .AddInterceptors(
                new TenantSelladoInterceptor(tenant),
                new TenantRlsConnectionInterceptor(tenant, new SinClienteActivo(),
                    new CurrentUserServiceFalso(usuarioId, Roles.Administrador, tenantOrigenId: _tenantPlataforma),
                    BaseDatosPostgresDePruebas.FirmanteContextoRls));
        if (perdida is not null) opciones.AddInterceptors(perdida);
        return new CaeManagerDbContext(opciones.Options, new EphemeralDataProtectionProvider(), tenant);
    }

    private sealed class TenantFijo(Guid tenantId) : ITenantActual
    {
        public Guid? TenantId => tenantId;
    }

    private sealed class SinClienteActivo : IClienteActivoSeleccionado
    {
        public Guid? TenantIdSeleccionado => null;
        public Guid? AsignacionOperacionIdSeleccionada => null;
        public Guid? SesionPrivilegiadaIdSeleccionada => null;
    }

    private sealed class SinSesionPrivilegiada : ISesionPrivilegiadaActual
    {
        public Task<SesionPrivilegiadaActiva?> ObtenerAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<SesionPrivilegiadaActiva?>(null);

        public Task<SesionPrivilegiadaActiva?> RevalidarAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<SesionPrivilegiadaActiva?>(null);
    }

    /// <summary>Se salta a propósito la barrera de Application para observar la de la base.</summary>
    private sealed class AutorizacionQueSiempreDiceGlobal : IAutorizacionAdminPlataforma
    {
        public Task<bool> PuedeSobreTenantAsync(Guid usuarioId, Guid tenantObjetivoId, CancellationToken cancellationToken = default) =>
            Task.FromResult(true);

        public Task<bool> PuedeGlobalmenteAsync(Guid usuarioId, CancellationToken cancellationToken = default) =>
            Task.FromResult(true);
    }
}
