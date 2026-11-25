using CaeManager.Domain.Inbound.EvidenciasInbound;
using FluentAssertions;
using Xunit;

namespace CaeManager.Domain.Tests.Inbound.EvidenciasInbound;

/// <summary>Q15 (2026-11-25): el lote solo vale para el mismo requisito del mismo Trabajador en varios Centros.</summary>
public class ReglaLoteValidacionInboundTests
{
    private static readonly Guid Trabajador = Guid.NewGuid();
    private static readonly Guid Requisito = Guid.NewGuid();
    private static readonly Guid Documento = Guid.NewGuid();

    private static ElementoLoteValidacionInbound Elemento(
        Guid? trabajador = null, Guid? requisito = null, Guid? documento = null, Guid? contrato = null) =>
        new(contrato ?? Guid.NewGuid(), documento ?? Documento, trabajador ?? Trabajador, requisito ?? Requisito);

    [Fact]
    public void Mismo_requisito_del_mismo_Trabajador_en_varios_Centros_es_un_lote_valido()
    {
        ElementoLoteValidacionInbound[] lote = [Elemento(), Elemento(), Elemento()];

        ReglaLoteValidacionInbound.MotivoDeRechazo(lote).Should().BeNull();
        ReglaLoteValidacionInbound.EsLoteValido(lote).Should().BeTrue();
    }

    [Fact]
    public void Un_solo_elemento_es_un_lote_valido()
    {
        ReglaLoteValidacionInbound.EsLoteValido([Elemento()]).Should().BeTrue();
    }

    [Fact]
    public void Documentos_distintos_del_mismo_Trabajador_y_requisito_se_rechazan()
    {
        ElementoLoteValidacionInbound[] lote = [Elemento(), Elemento(documento: Guid.NewGuid())];

        ReglaLoteValidacionInbound.MotivoDeRechazo(lote).Should().Be(MotivoRechazoLoteValidacionInbound.DocumentosDistintos);
    }

    [Fact]
    public void Requisitos_distintos_del_mismo_Trabajador_se_rechazan()
    {
        ElementoLoteValidacionInbound[] lote = [Elemento(), Elemento(requisito: Guid.NewGuid(), documento: Guid.NewGuid())];

        ReglaLoteValidacionInbound.MotivoDeRechazo(lote).Should().Be(MotivoRechazoLoteValidacionInbound.RequisitosDistintos);
    }

    [Fact]
    public void Trabajadores_distintos_con_el_mismo_requisito_se_rechazan()
    {
        ElementoLoteValidacionInbound[] lote = [Elemento(), Elemento(trabajador: Guid.NewGuid())];

        ReglaLoteValidacionInbound.MotivoDeRechazo(lote).Should().Be(MotivoRechazoLoteValidacionInbound.TrabajadoresDistintos);
    }

    [Fact]
    public void El_mismo_Centro_dos_veces_no_es_un_lote_de_varios_Centros()
    {
        var contrato = Guid.NewGuid();
        ElementoLoteValidacionInbound[] lote = [Elemento(contrato: contrato), Elemento(contrato: contrato)];

        ReglaLoteValidacionInbound.MotivoDeRechazo(lote).Should().Be(MotivoRechazoLoteValidacionInbound.CentroRepetido);
    }

    [Fact]
    public void Un_lote_vacio_se_rechaza()
    {
        ReglaLoteValidacionInbound.MotivoDeRechazo([]).Should().Be(MotivoRechazoLoteValidacionInbound.LoteVacio);
    }

    [Fact]
    public void Un_Documento_de_la_Empresa_contratista_sin_Trabajador_nunca_entra_en_lote()
    {
        ElementoLoteValidacionInbound[] lote = [new(Guid.NewGuid(), Documento, null, Requisito)];

        ReglaLoteValidacionInbound.MotivoDeRechazo(lote).Should().Be(MotivoRechazoLoteValidacionInbound.ElementoSinTrabajador);
    }

    [Fact]
    public void Un_Documento_sin_tipo_en_el_catalogo_no_entra_en_lote()
    {
        ElementoLoteValidacionInbound[] lote = [new(Guid.NewGuid(), Documento, Trabajador, null)];

        ReglaLoteValidacionInbound.MotivoDeRechazo(lote).Should().Be(MotivoRechazoLoteValidacionInbound.ElementoSinRequisito);
    }
}
