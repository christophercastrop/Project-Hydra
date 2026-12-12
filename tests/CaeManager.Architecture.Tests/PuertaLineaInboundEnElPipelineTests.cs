using CaeManager.Application.Common;
using CaeManager.Application.DependencyInjection;
using CaeManager.Application.Inbound.Comercial;
using FluentAssertions;
using MediatR;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace CaeManager.Architecture.Tests;

/// <summary>
/// La puerta por producto de Inbound (ADR-013 § 4.5, M-10 y N-5; R2-02) está en el pipeline y en su sitio:
/// <see cref="PuertaLineaInboundBehavior{TRequest,TResponse}"/> se registra una vez, después de la guarda por servicio y del
/// límite del Tenant TEC participante, y antes de la validación y de la elevación a <c>cae_app_aprovisionamiento</c>.
///
/// <para>
/// La otra mitad de N-5, que todo comando de escritura del lado del Tenant TCE lleve <see cref="IComandoInbound"/>, la exige
/// <see cref="ComandosInboundConGuardaDeServicioTests"/> (el mismo marcador abre la guarda por servicio y esta puerta). Lo que
/// no demuestra: que la puerta falle cerrada (<c>PuertaLineaInboundBehaviorTests</c>, Application.Tests) ni la lectura real
/// de la línea bajo la RLS de <c>ProductosContratados</c> (integración, en CI).
/// </para>
/// </summary>
public class PuertaLineaInboundEnElPipelineTests
{
    private static List<Type?> Behaviors()
    {
        var servicios = new ServiceCollection();
        servicios.AddApplication();
        return servicios.Where(d => d.ServiceType == typeof(IPipelineBehavior<,>)).Select(d => d.ImplementationType).ToList();
    }

    [Fact]
    public void La_puerta_de_la_linea_Inbound_esta_registrada_una_vez()
    {
        Behaviors().Count(b => b == typeof(PuertaLineaInboundBehavior<,>)).Should().Be(1,
            "sin la puerta, un IComandoInbound de un Tenant sin línea Inbound vigente llega al handler (R2-02)");
    }

    [Fact]
    public void La_puerta_va_despues_del_papel_y_antes_del_handler()
    {
        var behaviors = Behaviors();
        int Indice(Type tipo)
        {
            var indice = behaviors.IndexOf(tipo);
            indice.Should().BeGreaterThanOrEqualTo(0, $"{tipo.Name} tiene que estar registrado para comparar el orden");
            return indice;
        }

        var puerta = Indice(typeof(PuertaLineaInboundBehavior<,>));
        puerta.Should().BeGreaterThan(Indice(typeof(AutorizacionEscrituraBehavior<,>)));
        puerta.Should().BeGreaterThan(Indice(typeof(GuardaPorServicioBehavior<,>)),
            "un comando con el papel equivocado ni siquiera lee la línea");
        puerta.Should().BeGreaterThan(Indice(typeof(LimiteTenantTecBehavior<,>)));
        puerta.Should().BeLessThan(Indice(typeof(AmbitoInboundBehavior<,>)),
            "el ámbito de petición de Inbound se abre después, solo alrededor del handler");
        puerta.Should().BeLessThan(Indice(typeof(ValidationBehavior<,>)), "antes de llegar al handler");
        puerta.Should().BeLessThan(Indice(typeof(ElevacionEscrituraAprovisionamientoBehavior<,>)),
            "la línea se lee con el rol de la petición, nunca elevado");
    }
}
