using Bunit;
using CaeManager.Domain.Inbound.ContratosAcceso;
using CaeManager.Web.Components.DesignSystem;
using CaeManager.Web.Features.Inbound.ContratosAcceso.Pages;
using FluentAssertions;

namespace CaeManager.Web.Tests;

/// <summary>Pastilla «Agrupar» del listado de contratos de acceso, como en los listados de gestión documental.</summary>
public partial class ContratosAccesoPantallasTests
{
    [Theory]
    [InlineData("centro", "Planta Zaragoza Norte")]
    [InlineData("empresa", "Montajes Moncayo S.L.")]
    public async Task Agrupar_reune_los_contratos_bajo_una_cabecera_plegada(string clave, string nombre)
    {
        Preparar(ContratoNuevo(EstadoContratoAcceso.Activo), ContratoNuevo(EstadoContratoAcceso.Suspendido));
        var cut = Cargada(Render<ContratosAccesoLista>());
        cut.FindAll("tbody tr[data-contrato]").Should().HaveCount(2);

        await cut.InvokeAsync(() => cut.FindComponent<DesplegableAgrupar>().Instance.ValorChanged.InvokeAsync(clave));

        var cabecera = cut.FindComponent<CabeceraGrupoLista>().Instance;
        cabecera.Nombre.Should().Be(nombre);
        cabecera.Total.Should().Be(2);
        cut.FindAll("tbody tr[data-contrato]").Should().BeEmpty("los grupos nacen plegados");
        cut.FindComponents<PaginadorSimple>().Should().BeEmpty("agrupada, la lista entra entera");

        await cut.Find("tr.fila-grupo-tabla button").ClickAsync(new());
        cut.FindAll("tbody tr[data-contrato]").Should().HaveCount(2);

        await cut.InvokeAsync(() => cut.FindComponent<DesplegableAgrupar>().Instance.ValorChanged.InvokeAsync(null));
        cut.FindAll("tr.fila-grupo-tabla").Should().BeEmpty();
        cut.FindAll("tbody tr[data-contrato]").Should().HaveCount(2);
        cut.FindComponents<PaginadorSimple>().Should().ContainSingle();
    }
}
