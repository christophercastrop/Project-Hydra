using CaeManager.Application.Common;
using CaeManager.Application.Tenants;
using CaeManager.Domain.Integraciones;
using CaeManager.Domain.Notificaciones;
using CaeManager.Domain.Tenants;
using CaeManager.Infrastructure.Auditing;
using CaeManager.Infrastructure.Coordinacion;
using CaeManager.Infrastructure.Identity;
using CaeManager.Infrastructure.Integraciones;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using CaeManager.Infrastructure.Persistence.Interceptors;
using CaeManager.Infrastructure.Persistence.Repositories;
using FluentAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Xunit;

namespace CaeManager.IntegrationTests.Integraciones;

/// <summary>
/// El ciclo del aviso de correo retenido <b>como <c>cae_app_runtime</c></b>, con dos Tenants que tienen correo retenido
/// fuera de plazo: el de uno solo escribe a sus propios Administradores activos y sobre sus propias conexiones, y la vuelta
/// siguiente no duplica. La siembra va como propietario de la base.
/// </summary>
public class AvisoCorreoRetenidoBajoRlsTests : IAsyncLifetime
{
    private static readonly TimeSpan Plazo = TimeSpan.FromDays(7);

    private readonly string _cadenaConexion = BaseDatosPostgresDePruebas.CadenaConexionUnica();
    private readonly EphemeralDataProtectionProvider _proteccion = new();

    private CaeManagerDbContext _propietario = null!;
    private Guid _tenantPropio;
    private Guid _tenantAjeno;
    private Guid _administradorPropio;
    private Guid _buzonRetenido;
    private Guid _rolAdministrador;

    public async Task InitializeAsync()
    {
        var tenantPorAmbito = new TenantActualPorAmbito();
        _propietario = new CaeManagerDbContext(
            new DbContextOptionsBuilder<CaeManagerDbContext>()
                .UseNpgsql(_cadenaConexion, npgsql => npgsql.MigrationsAssembly("CaeManager.Migrations.PostgreSQL"))
                .AddInterceptors(new TenantSelladoInterceptor(tenantPorAmbito))
                .Options,
            _proteccion, tenantPorAmbito);
        await _propietario.Database.MigrateAsync();

        var tenantPropio = new Tenant("Tenant propietario del ciclo");
        var tenantAjeno = new Tenant("Tenant propietario ajeno");
        _propietario.Tenants.AddRange(tenantPropio, tenantAjeno);
        await _propietario.SaveChangesAsync();
        _tenantPropio = tenantPropio.Id;
        _tenantAjeno = tenantAjeno.Id;

        var normalizado = Roles.Administrador.ToUpperInvariant();
        var rol = await _propietario.Roles.SingleOrDefaultAsync(r => r.NormalizedName == normalizado);
        if (rol is null)
        {
            rol = new IdentityRole<Guid>(Roles.Administrador) { Id = Guid.NewGuid(), NormalizedName = normalizado };
            _propietario.Roles.Add(rol);
        }

        _rolAdministrador = rol.Id;
        _administradorPropio = AgregarCuenta(_tenantPropio, "administrador@propio.test", rol.Id);
        AgregarCuenta(_tenantPropio, "desactivado@propio.test", rol.Id, activa: false);
        AgregarCuenta(_tenantPropio, "sin-rol@propio.test", rolId: null);
        AgregarCuenta(_tenantAjeno, "administrador@ajeno.test", rol.Id);
        await _propietario.SaveChangesAsync();

        _buzonRetenido = await SembrarBuzonAsync(_tenantPropio, "retenido@propio.test", diasDesdeRecepcion: 8, retenido: true);
        await SembrarBuzonAsync(_tenantPropio, "en-plazo@propio.test", diasDesdeRecepcion: 6, retenido: true);
        await SembrarBuzonAsync(_tenantPropio, "pendiente@propio.test", diasDesdeRecepcion: 8, retenido: false);
        await SembrarBuzonAsync(_tenantAjeno, "retenido@ajeno.test", diasDesdeRecepcion: 8, retenido: true);
    }

    public async Task DisposeAsync()
    {
        await _propietario.DisposeAsync();
        await BaseDatosPostgresDePruebas.EliminarAsync(_cadenaConexion);
    }

    [Fact]
    public async Task El_ciclo_de_un_Tenant_avisa_solo_a_su_Administrador_activo_de_su_buzon_fuera_de_plazo_y_no_duplica()
    {
        await CicloAsync(_tenantPropio);
        await CicloAsync(_tenantPropio);

        var aviso = (await AvisosAsync()).Should().ContainSingle().Subject;
        aviso.TenantId.Should().Be(_tenantPropio);
        aviso.UsuarioDestinatarioId.Should().Be(_administradorPropio);
        aviso.EventoOrigenId.Should().Be(AvisoCorreoRetenidoHostedService.EventoAviso(_buzonRetenido));
        aviso.Mensaje.Should().Contain("retenido@propio.test");
        aviso.Leida.Should().BeFalse();
    }

    /// <summary>Sin el filtro de EF, lo que separa los Tenants en las tablas del ciclo es la política de la base.</summary>
    [Fact]
    public async Task Sin_el_filtro_de_consulta_la_base_solo_deja_ver_lo_del_Tenant_del_ciclo()
    {
        await CicloAsync(_tenantPropio);
        await CicloAsync(_tenantAjeno);
        (await AvisosAsync()).Select(n => n.TenantId).Should().BeEquivalentTo([_tenantPropio, _tenantAjeno], "control: hay avisos de los dos");

        using var ambito = AmbitoTenantExplicito.Establecer(_tenantPropio);
        await using var runtime = CrearRuntime();
        (await runtime.NotificacionesUsuario.IgnoreQueryFilters().Select(n => n.TenantId).ToListAsync()).Should().Equal(_tenantPropio);
        (await runtime.ConexionesIntegracion.IgnoreQueryFilters().Select(c => c.TenantId).ToListAsync())
            .Should().HaveCount(3).And.OnlyContain(id => id == _tenantPropio);
        (await runtime.EventosWebhook.IgnoreQueryFilters().Select(e => e.TenantId).ToListAsync())
            .Should().HaveCount(3).And.OnlyContain(id => id == _tenantPropio);
    }

    [Fact]
    public async Task Leido_no_se_reabre_mientras_siga_el_mismo_correo_y_si_con_una_retencion_posterior()
    {
        await CicloAsync(_tenantPropio);
        await _propietario.NotificacionesUsuario.IgnoreQueryFilters()
            .ExecuteUpdateAsync(s => s.SetProperty(n => n.Leida, true));

        await CicloAsync(_tenantPropio);
        (await AvisosAsync()).Should().ContainSingle().Which.Leida.Should().BeTrue();

        // El aviso se presentó hace tres días, cuando el correo de hoy aún no había cumplido el plazo.
        await _propietario.NotificacionesUsuario.IgnoreQueryFilters()
            .ExecuteUpdateAsync(s => s.SetProperty(n => n.CreadaEnUtc, DateTime.UtcNow.AddDays(-3)));

        await CicloAsync(_tenantPropio);
        (await AvisosAsync()).Should().ContainSingle().Which.Leida.Should().BeFalse();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Quien_deja_de_ser_Administrador_activo_pierde_el_aviso_sin_leer_y_lo_recupera_al_volver(bool pierdeElRol)
    {
        await CicloAsync(_tenantPropio);
        var primero = (await AvisosAsync()).Should().ContainSingle().Subject;

        await CambiarAdministradorAsync(pierdeElRol, administrador: false);
        (await CicloAsync(_tenantPropio)).Should().Be(1, "queda una conexión con correo retenido y nadie a quien avisar");
        (await AvisosAsync()).Should().BeEmpty();

        await CambiarAdministradorAsync(pierdeElRol, administrador: true);
        (await CicloAsync(_tenantPropio)).Should().Be(0);
        var segundo = (await AvisosAsync()).Should().ContainSingle().Subject;
        segundo.Id.Should().NotBe(primero.Id);
        segundo.UsuarioDestinatarioId.Should().Be(_administradorPropio);
        segundo.Leida.Should().BeFalse();
    }

    /// <summary>
    /// Un ciclo completo del servicio con la redacción de eventos apagada. El primero de los dos Tenants que se procese
    /// falla: el otro recibe su aviso y el registro no lleva el mensaje de la excepción.
    /// </summary>
    [Fact]
    public async Task Con_la_redaccion_apagada_y_un_Tenant_que_falla_el_siguiente_se_procesa_y_el_registro_no_lleva_el_mensaje()
    {
        const string direccion = "persona@ejemplo.test";
        Guid? tenantFallido = null;
        var registro = new RegistroCapturado();
        await using var servicios = new ServiceCollection()
            .AddSingleton<ITenantsQueryContext>(_propietario)
            .AddScoped(_ =>
            {
                var tenantId = AmbitoTenantExplicito.TenantIdActual;
                if (tenantFallido is null && (tenantId == _tenantPropio || tenantId == _tenantAjeno))
                {
                    tenantFallido = tenantId;
                    throw new IOException($"Conexión cerrada al leer {direccion}");
                }

                return CrearRuntime();
            })
            .AddScoped<INotificacionUsuarioRepository, NotificacionUsuarioRepository>()
            .BuildServiceProvider();
        var lider = new LiderDeUnCiclo();
        using var servicio = new AvisoCorreoRetenidoHostedService(
            servicios.GetRequiredService<IServiceScopeFactory>(), lider,
            Options.Create(new RetencionEventosWebhookOptions { Activa = false, DiasRetencion = Plazo.Days }), registro);

        await servicio.StartAsync(CancellationToken.None);
        await lider.Terminado.WaitAsync(TimeSpan.FromMinutes(2));
        await servicio.StopAsync(CancellationToken.None);

        tenantFallido.Should().NotBeNull();
        (await AvisosAsync()).Should().ContainSingle()
            .Which.TenantId.Should().Be(tenantFallido == _tenantPropio ? _tenantAjeno : _tenantPropio);
        registro.Entradas.Should().ContainSingle(e => e.Nivel == LogLevel.Error)
            .Which.Texto.Should().Contain(tenantFallido!.Value.ToString()).And.Contain(nameof(IOException));
        registro.Entradas.Should().NotContain(e => e.Texto.Contains(direccion));
    }

    [Fact]
    public async Task Sin_ningun_Administrador_activo_registra_una_advertencia_con_el_Tenant_y_el_numero_de_conexiones()
    {
        await CambiarAdministradorAsync(porElRol: true, administrador: false);
        var registro = new RegistroCapturado();
        await using var servicios = new ServiceCollection()
            .AddScoped(_ => CrearRuntime())
            .AddScoped<INotificacionUsuarioRepository, NotificacionUsuarioRepository>()
            .BuildServiceProvider();
        using var servicio = new AvisoCorreoRetenidoHostedService(
            servicios.GetRequiredService<IServiceScopeFactory>(), new LiderDeUnCiclo(),
            Options.Create(new RetencionEventosWebhookOptions { DiasRetencion = Plazo.Days }), registro);

        await servicio.ProcesarTenantsAsync([_tenantPropio, _tenantAjeno], CancellationToken.None);

        var advertencia = registro.Entradas.Should().ContainSingle().Subject;
        advertencia.Nivel.Should().Be(LogLevel.Warning);
        advertencia.Texto.Should().Contain(_tenantPropio.ToString()).And.Contain(" 1 conexiones").And.NotContain("@");
        (await AvisosAsync()).Should().ContainSingle().Which.TenantId.Should().Be(_tenantAjeno);
    }

    /// <summary>Quita o devuelve al Administrador propio su condición de destinatario: por el rol o por la activación de la cuenta.</summary>
    private async Task CambiarAdministradorAsync(bool porElRol, bool administrador)
    {
        if (porElRol)
        {
            var asignacion = await _propietario.UserRoles.SingleOrDefaultAsync(r => r.UserId == _administradorPropio);
            if (administrador) _propietario.UserRoles.Add(new IdentityUserRole<Guid> { UserId = _administradorPropio, RoleId = _rolAdministrador });
            else _propietario.UserRoles.Remove(asignacion!);
        }
        else
        {
            var cuenta = await _propietario.Users.IgnoreQueryFilters().SingleAsync(u => u.Id == _administradorPropio);
            if (administrador) cuenta.Reactivar();
            else cuenta.Desactivar();
        }

        await _propietario.SaveChangesAsync();
    }

    private async Task<int> CicloAsync(Guid tenantId)
    {
        using var ambito = AmbitoTenantExplicito.Establecer(tenantId);
        await using var runtime = CrearRuntime();
        return await AvisoCorreoRetenidoHostedService.AvisarTenantAsync(
            runtime, new NotificacionUsuarioRepository(runtime), tenantId, Plazo, CancellationToken.None);
    }

    private Task<List<NotificacionUsuario>> AvisosAsync() =>
        _propietario.NotificacionesUsuario.IgnoreQueryFilters().AsNoTracking().ToListAsync();

    private Guid AgregarCuenta(Guid tenantId, string email, Guid? rolId, bool activa = true)
    {
        var cuenta = new ApplicationUser
        {
            Id = Guid.NewGuid(),
            TenantId = tenantId,
            NombreCompleto = "Cuenta de prueba",
            UserName = email,
            NormalizedUserName = email.ToUpperInvariant(),
            Email = email,
            NormalizedEmail = email.ToUpperInvariant(),
        };
        if (!activa) cuenta.Desactivar();
        _propietario.Users.Add(cuenta);
        if (rolId is { } rol) _propietario.UserRoles.Add(new IdentityUserRole<Guid> { UserId = cuenta.Id, RoleId = rol });
        return cuenta.Id;
    }

    private async Task<Guid> SembrarBuzonAsync(Guid tenantId, string email, int diasDesdeRecepcion, bool retenido)
    {
        using var ambito = AmbitoTenantExplicito.Establecer(tenantId);
        var buzon = new ConexionIntegracion(email, $"Buzón {email.Split('@')[0]}");
        var evento = new EventoWebhook(buzon.Id, "{}");
        if (retenido)
            evento.EsperarVerificacion("sin verificar", evento.FechaRecepcionUtc + EventoWebhook.TopeEsperaVerificacion);
        _propietario.ConexionesIntegracion.Add(buzon);
        _propietario.EventosWebhook.Add(evento);
        _propietario.Entry(evento).Property(e => e.FechaRecepcionUtc).CurrentValue = DateTime.UtcNow.AddDays(-diasDesdeRecepcion);
        await _propietario.SaveChangesAsync();
        return buzon.Id;
    }

    private CaeManagerDbContext CrearRuntime()
    {
        var tenant = new TenantActualPorAmbito();
        var opciones = new DbContextOptionsBuilder<CaeManagerDbContext>()
            .UseNpgsql(BaseDatosPostgresDePruebas.CadenaComoRuntime(_cadenaConexion))
            .AddInterceptors(
                new AuditoriaInterceptor(new ActorFijo(ActorAuditoria.SinResolver)),
                new TenantSelladoInterceptor(tenant),
                new TenantRlsConnectionInterceptor(tenant, new SinClienteActivo(), new CurrentUserServiceFalso(), BaseDatosPostgresDePruebas.FirmanteContextoRls),
                new ConcurrenciaOptimistaInterceptor())
            .Options;
        return new CaeManagerDbContext(opciones, _proteccion, tenant);
    }

    /// <summary>Avisa cuando termina el primer ciclo; el siguiente es a las 24 horas.</summary>
    private sealed class LiderDeUnCiclo : IEleccionLiderService
    {
        private readonly TaskCompletionSource _terminado = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task Terminado => _terminado.Task;

        public async Task<bool> IntentarEjecutarComoLiderAsync(
            string clave, Func<CancellationToken, Task> trabajo, CancellationToken cancellationToken)
        {
            try
            {
                await trabajo(cancellationToken);
                _terminado.TrySetResult();
                return true;
            }
            catch (Exception ex)
            {
                _terminado.TrySetException(ex);
                throw;
            }
        }
    }

    private sealed class RegistroCapturado : ILogger<AvisoCorreoRetenidoHostedService>
    {
        public List<(LogLevel Nivel, string Texto)> Entradas { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) =>
            Entradas.Add((logLevel, $"{formatter(state, exception)} {exception}"));
    }

    private sealed class ActorFijo(ActorAuditoria actor) : IActorAuditoria
    {
        public Task<ActorAuditoria> ObtenerAsync() => Task.FromResult(actor);

        public ActorAuditoria? ObtenerSiYaEstaResuelto() => actor;
    }

    private sealed class TenantActualPorAmbito : ITenantActual
    {
        public Guid? TenantId => AmbitoTenantExplicito.TenantIdActual;
    }

    private sealed class SinClienteActivo : IClienteActivoSeleccionado
    {
        public Guid? TenantIdSeleccionado => null;
        public Guid? AsignacionOperacionIdSeleccionada => null;
        public Guid? SesionPrivilegiadaIdSeleccionada => null;
    }
}
