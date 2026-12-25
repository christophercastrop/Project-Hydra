using System.Reflection;
using CaeManager.Application.Common;
using CaeManager.Application.Integraciones;
using CaeManager.Application.Tenants;
using CaeManager.Application.Tests.Comercial;
using CaeManager.Domain.Integraciones;
using CaeManager.Domain.Tenants;
using CaeManager.Infrastructure.Configuracion;
using CaeManager.Infrastructure.Coordinacion;
using CaeManager.Infrastructure.Integraciones;
using CaeManager.Infrastructure.Persistence;
using CaeManager.Web.Tests.Coordinacion;
using CaeManager.Web.Tests.Email;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Xunit;

namespace CaeManager.Web.Tests.Integraciones;

public class BuzonesHostedRegistroSinDatosPersonalesTests
{
    private const string DireccionPersonal = "persona@ejemplo.test";

    [Theory]
    [InlineData(true, "Falló un ciclo de recuperación del hueco de correo.")]
    [InlineData(false, "Falló la recuperación del hueco de correo del Tenant propietario {TenantId}; se continúa con el resto de Tenants en este ciclo.")]
    public async Task Recuperacion_del_hueco_conserva_el_diagnostico_sin_datos_personales(bool falloDeCiclo, string textoFijo)
    {
        var registro = new RegistroQueCapturaTodo<RecuperacionHuecoCorreoHostedService>();
        var tenantPropietario = new Tenant("Tenant propietario de prueba");
        using var servicios = CrearServicios<IRegistroAutomatizacionesService>(tenantPropietario);
        using var servicio = new RecuperacionHuecoCorreoHostedService(
            servicios.GetRequiredService<IServiceScopeFactory>(), new LiderFalso(falloDeCiclo), registro);

        await EjecutarUnCicloAsync(servicio, "IntentarRecuperarAsync");

        ComprobarRegistro(registro, textoFijo, falloDeCiclo ? null : tenantPropietario.Id);
    }

    [Theory]
    [InlineData(true, "Falló un ciclo de reintento de la verificación de identidad de los buzones.")]
    [InlineData(false, "Falló el reintento de verificación de identidad de los buzones del Tenant propietario {TenantId}; se continúa con el resto.")]
    public async Task Reintento_de_verificacion_conserva_el_diagnostico_sin_datos_personales(bool falloDeCiclo, string textoFijo)
    {
        var registro = new RegistroQueCapturaTodo<ReintentoVerificacionIdentidadBuzonHostedService>();
        var tenantPropietario = new Tenant("Tenant propietario de prueba");
        using var servicios = CrearServicios<CompletarIdentidadBuzonService>(tenantPropietario);
        using var servicio = new ReintentoVerificacionIdentidadBuzonHostedService(
            servicios.GetRequiredService<IServiceScopeFactory>(), new LiderFalso(falloDeCiclo), registro);

        await EjecutarUnCicloAsync(servicio, "IntentarReintentarTodosLosTenantsAsync");

        ComprobarRegistro(registro, textoFijo, falloDeCiclo ? null : tenantPropietario.Id);
    }

    [Theory]
    [InlineData(true, "Falló un ciclo de redacción de payload de webhook.")]
    [InlineData(false, "Falló la redacción de payload de webhook del Tenant propietario {TenantId}; se continúa con el resto de Tenants en este ciclo.")]
    public async Task Redaccion_de_webhook_conserva_el_diagnostico_sin_datos_personales(bool falloDeCiclo, string textoFijo)
    {
        var registro = new RegistroQueCapturaTodo<RedaccionPayloadWebhookHostedService>();
        var tenantPropietario = new Tenant("Tenant propietario de prueba");
        using var servicios = CrearServicios<IEventoWebhookRepository>(tenantPropietario);
        using var servicio = new RedaccionPayloadWebhookHostedService(
            servicios.GetRequiredService<IServiceScopeFactory>(), new LiderFalso(falloDeCiclo),
            Options.Create(new RetencionEventosWebhookOptions { Activa = true }), registro);

        await EjecutarUnCicloAsync(servicio, "IntentarRedactarTodosLosTenantsAsync");

        ComprobarRegistro(registro, textoFijo, falloDeCiclo ? null : tenantPropietario.Id);
    }

    [Fact]
    public async Task Redaccion_de_webhook_alcanza_a_todos_los_Tenants_propietarios_sea_cual_sea_su_estado()
    {
        var activo = new Tenant("Tenant propietario activo");
        var suspendido = new Tenant("Tenant propietario suspendido");
        suspendido.Suspender();
        var eventos = new Dictionary<Guid, EventoWebhook> { [activo.Id] = EventoResuelto(), [suspendido.Id] = EventoResuelto() };
        var guardados = new List<Guid?>();
        var consultaTenants = new TenantsQueryContextFalso();
        consultaTenants.ListaTenants.AddRange([activo, suspendido]);
        using var servicios = new ServiceCollection()
            .AddSingleton<ITenantsQueryContext>(consultaTenants)
            .AddScoped(_ => SondeoConRetrocesoTests.Doble<IEventoWebhookRepository>.Crear(metodo =>
                metodo.Name == nameof(IEventoWebhookRepository.ObtenerParaRedactarAsync)
                    ? Task.FromResult<IReadOnlyList<EventoWebhook>>([eventos[AmbitoTenantExplicito.TenantIdActual!.Value]])
                    : null))
            .AddScoped(_ => SondeoConRetrocesoTests.Doble<IUnitOfWork>.Crear(metodo =>
            {
                if (metodo.Name == nameof(IUnitOfWork.SaveChangesAsync))
                    guardados.Add(AmbitoTenantExplicito.TenantIdActual);
                return null;
            }))
            .BuildServiceProvider();
        using var servicio = new RedaccionPayloadWebhookHostedService(
            servicios.GetRequiredService<IServiceScopeFactory>(), new LiderFalso(falla: false),
            Options.Create(new RetencionEventosWebhookOptions { Activa = true }),
            new RegistroQueCapturaTodo<RedaccionPayloadWebhookHostedService>());

        await EjecutarUnCicloAsync(servicio, "IntentarRedactarTodosLosTenantsAsync");

        eventos[activo.Id].PayloadCrudo.Should().Be(EventoWebhook.MarcadorPayloadRedactado, "control: el Tenant activo");
        eventos[suspendido.Id].PayloadCrudo.Should().Be(EventoWebhook.MarcadorPayloadRedactado,
            "el plazo de retención no depende del estado del Tenant propietario");
        guardados.Should().BeEquivalentTo(new Guid?[] { activo.Id, suspendido.Id }, "cada Tenant se guarda en su propio ámbito");
    }

    private static EventoWebhook EventoResuelto()
    {
        var evento = new EventoWebhook(Guid.NewGuid(), "contenido sintético");
        evento.MarcarEnProceso();
        evento.MarcarProcesado();
        return evento;
    }

    [Theory]
    [InlineData(true, "Falló un ciclo del aviso de correo retenido.")]
    [InlineData(false, "Falló el aviso de correo retenido del Tenant propietario {TenantId}; se continúa con el resto de Tenants en este ciclo.")]
    public async Task Aviso_de_correo_retenido_conserva_el_diagnostico_sin_datos_personales(bool falloDeCiclo, string textoFijo)
    {
        var registro = new RegistroQueCapturaTodo<AvisoCorreoRetenidoHostedService>();
        var tenantPropietario = new Tenant("Tenant propietario de prueba");
        using var servicios = CrearServicios<CaeManagerDbContext>(tenantPropietario);
        using var servicio = new AvisoCorreoRetenidoHostedService(
            servicios.GetRequiredService<IServiceScopeFactory>(), new LiderFalso(falloDeCiclo),
            Options.Create(new RetencionEventosWebhookOptions { Activa = false }), registro);

        await EjecutarUnCicloAsync(servicio, "AvisarATodosLosTenantsAsync");

        ComprobarRegistro(registro, textoFijo, falloDeCiclo ? null : tenantPropietario.Id);
    }

    private static void ComprobarRegistro<T>(RegistroQueCapturaTodo<T> registro, string textoFijo, Guid? tenantId)
    {
        registro.DebeEstarLimpioDeDatosPersonales(DireccionPersonal);
        var entrada = registro.Entradas.Should().ContainSingle(e => e.Nivel == LogLevel.Error).Which.Contenido;
        var mensaje = textoFijo.Replace("{TenantId}", tenantId?.ToString(), StringComparison.Ordinal);
        entrada.Should().Contain(mensaje).And.Contain($"Diagnostico={nameof(IOException)}").And.Contain(nameof(TimeoutException));
        if (tenantId is { } id)
            entrada.Should().Contain($"TenantId={id}");
    }

    private static ServiceProvider CrearServicios<T>(Tenant tenantPropietario) where T : class
    {
        var consultaTenants = new TenantsQueryContextFalso();
        consultaTenants.ListaTenants.Add(tenantPropietario);
        return new ServiceCollection()
            .AddSingleton<ITenantsQueryContext>(consultaTenants)
            .AddScoped<T>(_ => throw ExcepcionConDireccion())
            .BuildServiceProvider();
    }

    // Ejecuta el ciclo real, incluidos sus registros por Tenant propietario, sin esperar al temporizador.
    private static Task EjecutarUnCicloAsync(BackgroundService servicio, string nombreMetodo)
    {
        var tipo = servicio.GetType();
        var metodo = tipo.GetMethod(nombreMetodo, BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new MissingMethodException(tipo.FullName, nombreMetodo);
        return (Task)metodo.Invoke(servicio, [CancellationToken.None])!;
    }

    private static IOException ExcepcionConDireccion() =>
        new($"Conexión cerrada al leer {DireccionPersonal}", new TimeoutException($"Sin respuesta de {DireccionPersonal}"));

    private sealed class LiderFalso(bool falla) : IEleccionLiderService
    {
        public async Task<bool> IntentarEjecutarComoLiderAsync(
            string clave, Func<CancellationToken, Task> trabajo, CancellationToken cancellationToken)
        {
            if (falla)
                throw ExcepcionConDireccion();

            await trabajo(cancellationToken);
            return true;
        }
    }
}
