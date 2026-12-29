using CaeManager.IntegrationTests.Inbound.AccesoFisico;
using CaeManager.IntegrationTests.Inbound.AutorizacionesLectura;
using CaeManager.IntegrationTests.Inbound.InformacionCentro;
using Xunit.Abstractions;

namespace CaeManager.IntegrationTests.MultiTenancy;

internal static class AislamientoInboundI2
{
    internal static async Task<HashSet<Type>> EjecutarAsync(ITestOutputHelper salida)
    {
        var verificadas = new HashSet<Type>();
        await ProbarAsync(new BitacoraIngresosBajoRuntimeTests(), t => t.PermanenciaI2Async());
        await ProbarAsync(new InformacionCentroBajoRuntimeTests(), t => t.DescargasI2Async());
        await ProbarAsync(new LecturaInboundBajoRuntimeTests(salida), t => t.LecturasI2Async());
        return verificadas;

        async Task ProbarAsync<T>(T escenario, Func<T, Task<Type[]>> probar) where T : IAsyncLifetime
        {
            try
            {
                await escenario.InitializeAsync();
                verificadas.UnionWith(await probar(escenario));
            }
            finally
            {
                await escenario.DisposeAsync();
            }
        }
    }
}
