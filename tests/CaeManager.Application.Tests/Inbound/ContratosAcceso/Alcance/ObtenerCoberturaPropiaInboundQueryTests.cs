using CaeManager.Application.Common;
using CaeManager.Application.DependencyInjection;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.ContratosAcceso.Alcance;
using CaeManager.Application.Tests.Clientes;
using FluentAssertions;
using MediatR;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Xunit;

namespace CaeManager.Application.Tests.Inbound.ContratosAcceso.Alcance;

public class ObtenerCoberturaPropiaInboundQueryTests
{
    [Theory]
    [InlineData(CapacidadInbound.LeerInbound, true)]
    [InlineData(null, false)]
    public async Task Sin_la_capacidad_de_leer_Inbound_no_alcanza_nada(CapacidadInbound? concedida, bool alcanza)
    {
        var handler = new ObtenerCoberturaPropiaInboundQueryHandler(new AlcanceDatosServiceFalso(tieneAccesoTotal: true), new SoloCon(concedida));

        var cobertura = await handler.Handle(new ObtenerCoberturaPropiaInboundQuery(), CancellationToken.None);

        cobertura.Should().Be(alcanza ? cobertura with { SinRecorte = true, TenantEntero = true } : CoberturaDeAlcance.Ninguna);
    }

    /// <summary>
    /// Con el registro de <c>AddApplication</c>: el lector, MediatR y el behavior que abre el ámbito de Inbound. Los demás
    /// behaviors piden Infrastructure y no entran.
    /// </summary>
    [Fact]
    public async Task El_lector_la_pide_por_el_pipeline_que_es_quien_abre_el_ambito_de_Inbound()
    {
        IServiceCollection servicios = new ServiceCollection();
        foreach (var registro in new ServiceCollection().AddApplication().Where(d =>
                     d.ServiceType != typeof(IPipelineBehavior<,>) || d.ImplementationType == typeof(AmbitoInboundBehavior<,>)))
            servicios.Add(registro);
        servicios.RemoveAll<IAlcanceDatosService>();
        servicios.RemoveAll<IAutorizacionInbound>();
        var ambitos = new List<bool>();
        servicios.AddScoped<IAlcanceDatosService>(_ =>
        {
            ambitos.Add(AmbitoPeticionInbound.Activo);
            return new AlcanceDatosServiceFalso(tieneAccesoTotal: true);
        });
        servicios.AddSingleton<IAutorizacionInbound>(new SoloCon(CapacidadInbound.LeerInbound, ambitos));
        servicios.AddLogging();
        await using var proveedor = servicios.BuildServiceProvider();
        await using var ambito = proveedor.CreateAsyncScope();

        var cobertura = await ambito.ServiceProvider.GetRequiredService<ILectorCoberturaInbound>().LeerAsync(CancellationToken.None);

        cobertura.SinRecorte.Should().BeTrue();
        ambitos.Last().Should().BeTrue("fuera del ámbito, el alcance con papel Inbound está vacío");
        AmbitoPeticionInbound.Activo.Should().BeFalse();
    }

    private sealed class SoloCon(CapacidadInbound? concedida, List<bool>? ambitos = null) : IAutorizacionInbound
    {
        public Task<bool> TieneAsync(CapacidadInbound capacidad, CancellationToken cancellationToken)
        {
            ambitos?.Add(AmbitoPeticionInbound.Activo);
            return Task.FromResult(capacidad == concedida);
        }
    }
}