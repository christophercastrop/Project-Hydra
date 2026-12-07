using System.Reflection;
using CaeManager.Application.Tenants;
using CaeManager.Application.Tests.Comercial;
using CaeManager.Domain.Tenants;
using CaeManager.Infrastructure.BandejaSalida;
using CaeManager.Infrastructure.Coordinacion;
using CaeManager.Infrastructure.Dashboard;
using CaeManager.Infrastructure.EstadoMaterializado;
using CaeManager.Infrastructure.Exportacion;
using CaeManager.Infrastructure.Persistence;
using CaeManager.Web.Tests.Email;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace CaeManager.Web.Tests.Observabilidad;

public class ProcesosInfraestructuraRegistroSinDatosPersonalesTests
{
    private const string DireccionPersonal = "persona@ejemplo.test";

    [Fact]
    public async Task El_despachador_conserva_los_ids_si_falla_anotar_el_fallo_del_evento()
    {
        var tenant = new Tenant("Tenant propietario de prueba");
        var eventoId = Guid.NewGuid();
        var registro = new RegistroQueCapturaTodo<DespachadorBandejaSalida>();
        using var servicios = CrearServiciosConFallo<CaeManagerDbContext>(tenant);
        var despachador = new DespachadorBandejaSalida(
            servicios.GetRequiredService<IServiceScopeFactory>(), TimeProvider.System, registro);

        await InvocarAsync(despachador, "AnotarFalloDelDespachoAsync",
            tenant.Id, eventoId, ExcepcionConDireccion(), CancellationToken.None);

        ComprobarRegistro(registro,
            $"No se pudo anotar el fallo del evento {eventoId} del Tenant propietario {tenant.Id}; se reclamará al vencer el plazo.",
            $"EventoId={eventoId}", $"TenantId={tenant.Id}");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task El_servicio_de_despacho_sanea_el_fallo_del_ciclo_o_del_tenant_propietario(bool fallaCiclo)
    {
        var tenant = new Tenant("Tenant propietario de prueba");
        var registro = new RegistroQueCapturaTodo<DespachadorBandejaSalidaHostedService>();
        using var servicios = CrearServiciosConFallo<CaeManagerDbContext>(tenant);
        var ambitos = servicios.GetRequiredService<IServiceScopeFactory>();
        var despachador = new DespachadorBandejaSalida(ambitos, TimeProvider.System, NullLogger<DespachadorBandejaSalida>.Instance);
        using var lider = new LiderQueFalla();
        using var servicio = new DespachadorBandejaSalidaHostedService(ambitos, lider, despachador, registro);

        if (fallaCiclo)
        {
            await lider.EjecutarUnCicloAsync(servicio);
            ComprobarRegistro(registro, "Falló un ciclo del despachador de la bandeja de salida.", "CodigoError=DespachoSalida.CicloFallido");
        }
        else
        {
            await servicio.ProcesarAsync(CancellationToken.None);
            ComprobarRegistro(registro, $"Falló el despacho de la bandeja de salida del Tenant propietario {tenant.Id}; se continúa con el resto.",
                $"TenantId={tenant.Id}");
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task El_cierre_mensual_sanea_el_fallo_del_ciclo_o_del_tenant_beneficiario(bool fallaCiclo)
    {
        var tenant = new Tenant("Tenant beneficiario de prueba");
        var registro = new RegistroQueCapturaTodo<CierreMensualCuadroDireccionHostedService>();
        using var servicios = CrearServiciosConFallo<CaeManagerDbContext>(tenant);
        using var lider = new LiderQueFalla();
        using var servicio = new CierreMensualCuadroDireccionHostedService(
            servicios.GetRequiredService<IServiceScopeFactory>(), lider, TimeProvider.System, registro);

        if (fallaCiclo)
        {
            await lider.EjecutarUnCicloAsync(servicio);
            ComprobarRegistro(registro, "Falló el cierre mensual del Cuadro de dirección; se reintentará.",
                "CodigoError=CierreMensualCuadroDireccion.CicloFallido");
        }
        else
        {
            var error = await Assert.ThrowsAsync<AggregateException>(() => servicio.ProcesarAsync(CancellationToken.None));
            error.InnerExceptions.Should().ContainSingle().Which.Message.Should().Contain(DireccionPersonal);
            ComprobarRegistro(registro, $"Falló el cierre mensual del Tenant beneficiario {tenant.Id}.", $"TenantId={tenant.Id}");
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task El_cambio_de_dia_sanea_el_fallo_del_ciclo_o_del_tenant_propietario(bool fallaCiclo)
    {
        var tenant = new Tenant("Tenant propietario de prueba");
        var registro = new RegistroQueCapturaTodo<CambioDeDiaEstadoMaterializadoHostedService>();
        using var servicios = CrearServiciosConFallo<CambioDeDiaEstadoMaterializado>(tenant);
        using var lider = new LiderQueFalla();
        using var servicio = new CambioDeDiaEstadoMaterializadoHostedService(
            servicios.GetRequiredService<IServiceScopeFactory>(), lider, TimeProvider.System, null!, registro);

        if (fallaCiclo)
        {
            await lider.EjecutarUnCicloAsync(servicio);
            ComprobarRegistro(registro, "Falló un ciclo del cambio de día del estado materializado.",
                "CodigoError=EstadoMaterializado.CicloCambioDeDiaFallido");
        }
        else
        {
            await servicio.ProcesarAsync(CancellationToken.None);
            ComprobarRegistro(registro,
                $"Falló el cambio de día del estado materializado del Tenant propietario {tenant.Id} (1 seguidos); se continúa con el resto.",
                $"TenantId={tenant.Id}");
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task La_cola_del_estado_materializado_sanea_el_fallo_del_ciclo_o_del_tenant_propietario(bool fallaCiclo)
    {
        var tenant = new Tenant("Tenant propietario de prueba");
        var registro = new RegistroQueCapturaTodo<ColaEstadoMaterializadoHostedService>();
        using var servicios = CrearServiciosConFallo<ProcesadorColaEstadoMaterializado>(tenant);
        using var lider = new LiderQueFalla();
        using var servicio = new ColaEstadoMaterializadoHostedService(
            servicios.GetRequiredService<IServiceScopeFactory>(), lider, registro);

        if (fallaCiclo)
        {
            await lider.EjecutarUnCicloAsync(servicio);
            ComprobarRegistro(registro, "Falló un ciclo de la cola del estado materializado.",
                "CodigoError=EstadoMaterializado.CicloColaFallido");
        }
        else
        {
            await servicio.ProcesarAsync(CancellationToken.None);
            ComprobarRegistro(registro, $"Falló la cola del estado materializado del Tenant propietario {tenant.Id}; se continúa con el resto.",
                $"TenantId={tenant.Id}");
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task La_cola_de_exportacion_sanea_el_fallo_del_ciclo_o_del_tenant_propietario(bool fallaCiclo)
    {
        const string clavePaquete = "exportaciones/paquete-de-prueba.zip";
        const string urlPaquete = "https://almacen.ejemplo.test/descarga/paquete-de-prueba.zip";
        var tenant = new Tenant("Tenant propietario de prueba");
        var registro = new RegistroQueCapturaTodo<GeneradorExportacionCompletaHostedService>();
        using var servicios = CrearServiciosConFallo<CaeManagerDbContext>(tenant, () =>
            new IOException($"Falló la exportación de {DireccionPersonal} en {clavePaquete}.",
                new TimeoutException($"Sin respuesta de {urlPaquete}.")));
        using var lider = new LiderQueFalla();
        using var servicio = new GeneradorExportacionCompletaHostedService(
            servicios.GetRequiredService<IServiceScopeFactory>(), lider, TimeProvider.System, registro);

        if (fallaCiclo)
        {
            await lider.EjecutarUnCicloAsync(servicio);
            ComprobarRegistro(registro, "Falló un ciclo de la cola de exportaciones completas.", "CodigoError=ExportacionCompleta.CicloFallido");
        }
        else
        {
            await InvocarAsync(servicio, "ProcesarTodosLosTenantsAsync", CancellationToken.None);
            registro.DebeEstarLimpioDeDatosPersonales(clavePaquete, urlPaquete);
            ComprobarRegistro(registro, $"Falló la cola de exportaciones completas del Tenant propietario {tenant.Id}; se sigue con el resto.",
                $"TenantId={tenant.Id}");
        }
    }

    private static void ComprobarRegistro<T>(RegistroQueCapturaTodo<T> registro, string textoFijo, params string[] correlaciones)
    {
        registro.DebeEstarLimpioDeDatosPersonales(DireccionPersonal);
        var entrada = registro.Entradas.Should().ContainSingle(e => e.Nivel == LogLevel.Error).Which;
        entrada.Contenido.Should().Contain(textoFijo).And.Contain("Diagnostico=IOException").And.Contain(nameof(TimeoutException));
        foreach (var correlacion in correlaciones)
            entrada.Contenido.Should().Contain(correlacion);
    }

    private static ServiceProvider CrearServiciosConFallo<T>(Tenant tenant, Func<IOException>? crearExcepcion = null) where T : class
    {
        var consulta = new TenantsQueryContextFalso();
        consulta.ListaTenants.Add(tenant);
        return new ServiceCollection()
            .AddSingleton<ITenantsQueryContext>(consulta)
            .AddScoped<T>(_ => throw (crearExcepcion?.Invoke() ?? ExcepcionConDireccion()))
            .BuildServiceProvider();
    }

    private static Task InvocarAsync(object servicio, string nombre, params object[] argumentos)
    {
        var metodo = servicio.GetType().GetMethod(nombre, BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new MissingMethodException(servicio.GetType().FullName, nombre);
        return (Task)metodo.Invoke(servicio, argumentos)!;
    }

    private static IOException ExcepcionConDireccion() =>
        new($"No se pudo completar el trabajo de {DireccionPersonal}.", new TimeoutException($"Sin respuesta para {DireccionPersonal}."));

    private sealed class LiderQueFalla : IEleccionLiderService, IDisposable
    {
        private readonly CancellationTokenSource _cancelacion = new(TimeSpan.FromSeconds(5));

        public async Task EjecutarUnCicloAsync(BackgroundService servicio)
        {
            try
            {
                await InvocarAsync(servicio, "ExecuteAsync", _cancelacion.Token);
            }
            catch (OperationCanceledException) when (_cancelacion.IsCancellationRequested)
            {
                // El fallo ya se registró. La cancelación evita esperar al siguiente ciclo.
            }
        }

        public Task<bool> IntentarEjecutarComoLiderAsync(
            string clave, Func<CancellationToken, Task> trabajo, CancellationToken cancellationToken)
        {
            _cancelacion.Cancel();
            throw ExcepcionConDireccion();
        }

        public void Dispose() => _cancelacion.Dispose();
    }
}
