using CaeManager.Domain.Documentos;
using FluentAssertions;
using Xunit;

namespace CaeManager.Domain.Tests.Documentos;

public sealed class AccesoEnToleranciaMensualTests
{
    private static readonly DateOnly Vencimiento = new(2026, 2, 28);
    private static readonly DocumentoParaAcceso Documento = new(
        VigenciaDocumento.VenceEl(Vencimiento), Vencimiento.AddMonths(-1));

    [Fact]
    public void La_concesion_mas_corta_del_Centro_no_recorta_el_plazo_mensual_ni_lo_alarga()
    {
        var condiciones = new CondicionesDeAccesoDelCentro(null, 2) { ToleranciaMensualDias = 11 };
        var ultimoDia = Vencimiento.AddDays(11);

        ReglaBloqueoDeAcceso.ValidoParaAccederHasta(Documento, condiciones).Should().Be(ultimoDia);
        ReglaBloqueoDeAcceso.ValidoParaAcceder(Documento, condiciones, ultimoDia).Should().BeTrue();
        ReglaBloqueoDeAcceso.ValidoParaAcceder(Documento, condiciones, ultimoDia.AddDays(1)).Should().BeFalse();
    }

    [Fact]
    public void El_aviso_de_concesion_del_Centro_no_aparece_mientras_el_mensual_aun_cumple()
    {
        var condiciones = new CondicionesDeAccesoDelCentro(null, 10) { ToleranciaMensualDias = 4 };

        ReglaBloqueoDeAcceso.EnToleranciaHasta(Documento, condiciones, Vencimiento.AddDays(4)).Should().BeNull();
        ReglaBloqueoDeAcceso.EnToleranciaHasta(Documento, condiciones, Vencimiento.AddDays(5))
            .Should().Be(Vencimiento.AddDays(10));
    }
}
