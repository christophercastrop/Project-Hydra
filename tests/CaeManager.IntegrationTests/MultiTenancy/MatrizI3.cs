using CaeManager.Domain.Tenants;
using CaeManager.IntegrationTests.Arranque;
using CaeManager.IntegrationTests.Inbound.AutorizacionesLectura;
using FluentAssertions;

namespace CaeManager.IntegrationTests.MultiTenancy;

internal static class MatrizI3
{
    internal static async Task<HashSet<Type>> ComprobarAsync(EscalaYAislamientoFixture datos)
    {
        var tceA = new Tenant("Cliente empresarial Norte I3");
        var tceB = new Tenant("Cliente empresarial Sur I3");
        var tecA = new Tenant("Empresa contratista Norte I3");
        var tecB = new Tenant("Empresa contratista Sur I3");

        // Cada ejecución Inbound prepara su propia base con los mismos dos Tenants en posiciones inversas.
        async Task<HashSet<Type>> ComprobarSentidoAsync(
            LadoOperadorCae propio, LadoOperadorCae otro, Tenant tce, Tenant otroTce, Tenant tec, Tenant otroTec)
        {
            var casos = await EscriturasI3.ComprobarAsync(datos, propio, otro);
            casos.UnionWith(await new ConsultasI3(datos, propio, otro).EjecutarAsync());
            casos.UnionWith(await EvidenciasInboundBajoRuntimeTests.ComprobarI3Async(tce, otroTce));
            casos.Add(await RequerimientosTecBajoRuntimeTests.ComprobarI3Async(tec, otroTec));
            return casos;
        }

        var ida = await ComprobarSentidoAsync(datos.Piloto, datos.Otro, tceA, tceB, tecA, tecB);
        var vuelta = await ComprobarSentidoAsync(datos.Otro, datos.Piloto, tceB, tceA, tecB, tecA);
        ida.Should().NotBeEmpty().And.BeEquivalentTo(vuelta);
        return ida;
    }
}
