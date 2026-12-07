using CaeManager.Application.Tenants;
using CaeManager.Application.Tests.Comercial;
using CaeManager.Domain.Tenants;
using CaeManager.Infrastructure.Coordinacion;
using CaeManager.Infrastructure.Operaciones;
using CaeManager.Infrastructure.Persistence;
using CaeManager.Infrastructure.Seguridad;
using CaeManager.Web.Tests.Email;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace CaeManager.Web.Tests.Observabilidad;

public class ProcesosOperativosRegistroSinDatosPersonalesTests
{
    private const string Correo = "persona@ejemplo.test";

    [Fact]
    public async Task Un_fallo_de_ciclo_de_expiracion_registra_el_codigo_operativo()
    {
        var registro = new RegistroQueCapturaTodo<ExpiracionAsignacionesHostedService>();
        using var cancelacion = new CancellationTokenSource();
        using var servicio = new ExpiracionAsignacionesHostedService(null!, new LiderQueFalla(cancelacion), registro);

        await EjecutarUnCicloAsync(servicio, cancelacion.Token);

        Comprobar(registro, "Falló un ciclo de expiración de asignaciones operativas.",
            "CodigoError=ExpiracionAsignaciones.CicloFallido");
    }

    [Fact]
    public async Task Un_fallo_de_expiracion_de_un_Tenant_propietario_conserva_su_Id()
    {
        var registro = new RegistroQueCapturaTodo<ExpiracionAsignacionesHostedService>();
        var tenant = new Tenant("Tenant propietario de prueba");
        var consulta = new TenantsQueryContextFalso();
        consulta.ListaTenants.Add(tenant);
        using var servicios = new ServiceCollection()
            .AddSingleton<ITenantsQueryContext>(consulta)
            .AddScoped<CaeManagerDbContext>(_ => throw new IOException(Correo))
            .BuildServiceProvider();
        using var servicio = new ExpiracionAsignacionesHostedService(
            servicios.GetRequiredService<IServiceScopeFactory>(), null!, registro);

        await servicio.ProcesarAsync(default);

        Comprobar(registro, $"Falló la expiración de asignaciones del Tenant propietario {tenant.Id}; se continúa con el resto.",
            $"TenantId={tenant.Id}");
    }

    [Fact]
    public async Task Un_fallo_de_purga_de_inicios_de_sesion_registra_el_codigo_operativo()
    {
        var registro = new RegistroQueCapturaTodo<PurgaIniciosSesionHostedService>();
        using var cancelacion = new CancellationTokenSource();
        using var servicio = new PurgaIniciosSesionHostedService(null!, new LiderQueFalla(cancelacion), registro);

        await EjecutarUnCicloAsync(servicio, cancelacion.Token);

        Comprobar(registro, "Falló la purga de inicios de sesión fuera de retención.",
            "CodigoError=PurgaIniciosSesion.CicloFallido");
    }

    private static void Comprobar<T>(RegistroQueCapturaTodo<T> registro, string texto, string correlacion)
    {
        registro.DebeEstarLimpioDeDatosPersonales(Correo);
        registro.Entradas.Should().ContainSingle(entrada => entrada.Nivel == LogLevel.Error).Which.Contenido.Should()
            .Contain(texto).And.Contain(correlacion).And.Contain("Diagnostico=IOException");
    }

    private static async Task EjecutarUnCicloAsync(BackgroundService servicio, CancellationToken cancellationToken)
    {
        try
        {
            await servicio.StartAsync(cancellationToken);
            await servicio.ExecuteTask!.WaitAsync(TimeSpan.FromSeconds(5));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // El líder detiene el servicio al finalizar el primer ciclo.
        }
    }

    private sealed class LiderQueFalla(CancellationTokenSource cancelacion) : IEleccionLiderService
    {
        public async Task<bool> IntentarEjecutarComoLiderAsync(
            string clave, Func<CancellationToken, Task> trabajo, CancellationToken cancellationToken)
        {
            await cancelacion.CancelAsync();
            throw new IOException(Correo);
        }
    }
}
