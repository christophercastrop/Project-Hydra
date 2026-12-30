using CaeManager.Application.Dashboard.Queries;
using CaeManager.Application.Tests.Clientes;
using CaeManager.Application.Tests.Documentos;
using CaeManager.Domain.Documentos;
using FluentAssertions;
using Xunit;

namespace CaeManager.Application.Tests.Dashboard;

public class KpisDashboardSinDocumentosTests
{
    [Theory]
    [InlineData(true, false, 0, false)]
    [InlineData(false, false, 100, true)]
    [InlineData(false, true, 100, true)]
    [InlineData(true, true, 100, false)]
    public async Task Solo_los_requisitos_del_Centro_determinan_si_hay_algo_que_medir(
        bool exigido, bool subido, int tasa, bool sinDatos)
    {
        var mundo = new MundoAcreditaciones();
        var trabajador = mundo.Trabajador();
        mundo.Asignacion(trabajador, mundo.Centro());
        var tipo = mundo.Tipo(exigido ? RequisitoDocumental.Si : RequisitoDocumental.No);
        if (subido)
            mundo.DocumentoDe(trabajador, tipo);

        var kpis = await KpisDashboardConPendientesTests.Handler(mundo, new AlcanceDatosServiceFalso())
            .Handle(new ObtenerKpisDashboardQuery(), CancellationToken.None);

        kpis.DocumentosDeTrabajador.Should().Be(subido ? 1 : 0);
        kpis.Fraccion.Should().Be(new FraccionCumplimiento(exigido && subido ? 1 : 0, exigido ? 1 : 0));
        (kpis.TasaCumplimientoDocumental, kpis.SinDatos).Should().Be((tasa, sinDatos));
    }

    [Fact]
    public async Task El_mismo_Trabajador_en_dos_Centros_solo_aporta_los_pares_del_visible()
    {
        var mundo = new MundoAcreditaciones();
        var visible = mundo.Centro();
        var ajeno = mundo.Centro("Fuera de la cartera");
        var trabajador = mundo.Trabajador();
        mundo.Asignacion(trabajador, visible);
        mundo.Asignacion(trabajador, ajeno);
        mundo.DocumentoDe(trabajador, mundo.Tipo(RequisitoDocumental.Si));
        var extra = mundo.Tipo(RequisitoDocumental.No, nombre: "Solo en el otro Centro");
        mundo.TiposDocumentoContexto.ListaTiposDocumentoCentros.Add(new TipoDocumentoCentro(extra.Id, ajeno.Id, incluido: true));

        var parcial = new AlcanceDatosServiceFalso(tieneAccesoTotal: false, clienteIdsVisibles: [visible.ClienteId],
            trabajadorIdsVisibles: [trabajador.Id], centroIdsVisibles: [visible.Id]);
        var acotado = await KpisDashboardConPendientesTests.Handler(mundo, parcial)
            .Handle(new ObtenerKpisDashboardQuery(), CancellationToken.None);
        var entero = await KpisDashboardConPendientesTests.Handler(mundo, new AlcanceDatosServiceFalso())
            .Handle(new ObtenerKpisDashboardQuery(), CancellationToken.None);

        acotado.Fraccion.Should().Be(new FraccionCumplimiento(1, 1));
        entero.Fraccion.Should().Be(new FraccionCumplimiento(2, 3));
    }
}
