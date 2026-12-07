using CaeManager.Application.Common;
using CaeManager.Application.Configuracion;
using CaeManager.Application.Retencion;
using CaeManager.Application.Tenants;
using CaeManager.Domain.Tenants;
using CaeManager.Infrastructure.Configuracion;
using CaeManager.Infrastructure.Coordinacion;
using CaeManager.Infrastructure.Retencion;
using CaeManager.Web.Tests.Email;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Npgsql;
using Xunit;

namespace CaeManager.Web.Tests;

public class RetencionRegistroSinDatosPersonalesTests
{
    private const string TextoPrivado = "Documento de Persona Sintética TEST0002B";

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task El_barrido_registra_la_causa_la_pila_y_el_estado_sql_sin_datos_personales(bool falloDelCiclo)
    {
        var registro = new RegistroQueCapturaTodo<RetencionHostedService>();
        var automatizaciones = new RegistroAutomatizacion();
        await using var contexto = await ClienteActivoEndpointsAutorizacionTests.CrearContexto();
        var tenant = new Tenant("Tenant propietario de prueba");
        contexto.Add(tenant);
        await contexto.SaveChangesAsync();

        var excepcion = new IOException(TextoPrivado, new PostgresException("Ruta de archivo interna", "ERROR", "ERROR", "23505"));
        using var servicios = new ServiceCollection()
            .AddOptions()
            .AddSingleton<ITenantsQueryContext>(contexto)
            .AddSingleton<IRegistroAutomatizacionesService>(automatizaciones)
            .AddScoped<DeteccionPurgaService>(_ => throw excepcion)
            .BuildServiceProvider();
        using var servicio = new RetencionHostedService(
            servicios.GetRequiredService<IServiceScopeFactory>(), new Lider(falloDelCiclo ? excepcion : null), registro);
        using var limite = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        await servicio.StartAsync(limite.Token);
        try
        {
            while (registro.Entradas.Count == 0)
                await Task.Delay(20, limite.Token);
        }
        finally
        {
            await servicio.StopAsync(limite.Token);
        }

        registro.DebeEstarLimpioDeDatosPersonales(TextoPrivado, "Ruta de archivo interna", ".cs");
        var entrada = registro.Entradas.Should().ContainSingle(e => e.Nivel == LogLevel.Error).Which;
        entrada.Contenido.Should().Contain(nameof(IOException)).And.Contain(nameof(PostgresException))
            .And.Contain("23505").And.Contain(falloDelCiclo ? nameof(Lider.IntentarEjecutarComoLiderAsync) : nameof(RetencionHostedService));
        if (falloDelCiclo)
        {
            entrada.Contenido.Should().Contain("ciclo");
            automatizaciones.Fallos.Should().BeEmpty();
        }
        else
        {
            entrada.Contenido.Should().Contain(tenant.Id.ToString());
            automatizaciones.Fallos.Should().ContainSingle().Which.Should()
                .Be(((Guid?)tenant.Id, CatalogoAutomatizaciones.BarridoRetencionDatos, "No se pudo completar el barrido de retención."));
        }
    }

    private sealed class RegistroAutomatizacion : IRegistroAutomatizacionesService
    {
        public List<(Guid? TenantId, string TrabajoId, string? Mensaje)> Fallos { get; } = [];

        public Task<bool> EstaActivoAsync(string trabajoId, CancellationToken cancellationToken) => Task.FromResult(true);

        public Task RegistrarEjecucionAsync(string trabajoId, bool exitosa, CancellationToken cancellationToken,
            string? mensajeError = null, int? elementosEvaluados = null, int? elementosAfectados = null)
        {
            if (!exitosa)
                Fallos.Add((AmbitoTenantExplicito.TenantIdActual, trabajoId, mensajeError));
            return Task.CompletedTask;
        }
    }

    private sealed class Lider(Exception? fallo) : IEleccionLiderService
    {
        public async Task<bool> IntentarEjecutarComoLiderAsync(
            string clave, Func<CancellationToken, Task> trabajo, CancellationToken cancellationToken)
        {
            if (fallo is not null)
                throw fallo;
            await trabajo(cancellationToken);
            return true;
        }
    }
}
