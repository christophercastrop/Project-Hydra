using CaeManager.Domain.Inbound.EvidenciasInbound;
using FluentAssertions;
using Xunit;

namespace CaeManager.Domain.Tests.Inbound.EvidenciasInbound;

/// <summary>Q15 (2026-11-25): el lote solo vale para el mismo requisito del mismo Trabajador en varios Centros de un mismo Tenant TCE.</summary>
public class ReglaLoteValidacionInboundTests
{
    private static readonly Guid TenantTce = Guid.NewGuid();
    private static readonly Guid Trabajador = Guid.NewGuid();
    private static readonly Guid Requisito = Guid.NewGuid();
    private static readonly Guid Documento = Guid.NewGuid();

    private static ElementoLoteValidacionInbound Elemento(
        Guid? trabajador = null, Guid? requisito = null, Guid? documento = null, Guid? contrato = null, Guid? centro = null,
        Guid? tenantTce = null) =>
        new(tenantTce ?? TenantTce, centro ?? Guid.NewGuid(), contrato ?? Guid.NewGuid(), documento ?? Documento,
            trabajador ?? Trabajador, requisito ?? Requisito);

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

    [Theory]
    [InlineData("Trabajador", MotivoRechazoLoteValidacionInbound.ElementoSinTrabajador)]
    [InlineData("Requisito", MotivoRechazoLoteValidacionInbound.ElementoSinRequisito)]
    [InlineData("Documento", MotivoRechazoLoteValidacionInbound.ElementoConIdentificadorVacio)]
    [InlineData("Contrato", MotivoRechazoLoteValidacionInbound.ElementoConIdentificadorVacio)]
    [InlineData("Centro", MotivoRechazoLoteValidacionInbound.ElementoConIdentificadorVacio)]
    [InlineData("TenantTce", MotivoRechazoLoteValidacionInbound.ElementoConIdentificadorVacio)]
    public void Un_lote_unitario_exige_cada_identificador(string campo, MotivoRechazoLoteValidacionInbound motivo)
    {
        var elemento = campo switch
        {
            "Trabajador" => Elemento(trabajador: Guid.Empty),
            "Requisito" => Elemento(requisito: Guid.Empty),
            "Documento" => Elemento(documento: Guid.Empty),
            "Contrato" => Elemento(contrato: Guid.Empty),
            "Centro" => Elemento(centro: Guid.Empty),
            "TenantTce" => Elemento(tenantTce: Guid.Empty),
            _ => throw new ArgumentOutOfRangeException(nameof(campo)),
        };

        ReglaLoteValidacionInbound.MotivoDeRechazo([elemento]).Should().Be(motivo);
        ReglaLoteValidacionInbound.EsLoteValido([elemento]).Should().BeFalse();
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
    public void Dos_contratos_de_acceso_del_mismo_Centro_no_son_varios_Centros()
    {
        var centro = Guid.NewGuid();
        ElementoLoteValidacionInbound[] lote = [Elemento(centro: centro), Elemento(centro: centro)];

        lote[0].ContratoAccesoId.Should().NotBe(lote[1].ContratoAccesoId, "Q1: un Centro puede tener varios contratos de acceso a la vez");
        ReglaLoteValidacionInbound.MotivoDeRechazo(lote).Should().Be(MotivoRechazoLoteValidacionInbound.CentroRepetido);
    }

    [Fact]
    public void El_mismo_contrato_de_acceso_dos_veces_se_rechaza_aunque_lleguen_Centros_distintos()
    {
        var contrato = Guid.NewGuid();
        ElementoLoteValidacionInbound[] lote = [Elemento(contrato: contrato), Elemento(contrato: contrato)];

        ReglaLoteValidacionInbound.MotivoDeRechazo(lote).Should().Be(MotivoRechazoLoteValidacionInbound.CentroRepetido);
    }

    [Fact]
    public void Un_lote_entre_Tenants_TCE_distintos_se_rechaza()
    {
        ElementoLoteValidacionInbound[] lote = [Elemento(), Elemento(tenantTce: Guid.NewGuid())];

        ReglaLoteValidacionInbound.MotivoDeRechazo(lote).Should().Be(MotivoRechazoLoteValidacionInbound.TenantsTceDistintos);
    }

    [Fact]
    public void El_cruce_de_Tenants_TCE_es_el_primer_motivo_aunque_haya_otros()
    {
        ElementoLoteValidacionInbound[] conOtroTrabajador = [Elemento(), Elemento(tenantTce: Guid.NewGuid(), trabajador: Guid.NewGuid())];
        ElementoLoteValidacionInbound[] conUnoSinTrabajador =
            [Elemento(), new(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Documento, null, Requisito)];

        ReglaLoteValidacionInbound.MotivoDeRechazo(conOtroTrabajador).Should().Be(MotivoRechazoLoteValidacionInbound.TenantsTceDistintos);
        ReglaLoteValidacionInbound.MotivoDeRechazo(conUnoSinTrabajador).Should().Be(MotivoRechazoLoteValidacionInbound.TenantsTceDistintos);
    }

    [Fact]
    public void Un_lote_vacio_se_rechaza()
    {
        ReglaLoteValidacionInbound.MotivoDeRechazo([]).Should().Be(MotivoRechazoLoteValidacionInbound.LoteVacio);
    }

    [Fact]
    public void Un_Documento_de_la_Empresa_contratista_sin_Trabajador_nunca_entra_en_lote()
    {
        ElementoLoteValidacionInbound[] lote = [new(TenantTce, Guid.NewGuid(), Guid.NewGuid(), Documento, null, Requisito)];

        ReglaLoteValidacionInbound.MotivoDeRechazo(lote).Should().Be(MotivoRechazoLoteValidacionInbound.ElementoSinTrabajador);
    }

    [Fact]
    public void Un_Documento_sin_tipo_en_el_catalogo_no_entra_en_lote()
    {
        ElementoLoteValidacionInbound[] lote = [new(TenantTce, Guid.NewGuid(), Guid.NewGuid(), Documento, Trabajador, null)];

        ReglaLoteValidacionInbound.MotivoDeRechazo(lote).Should().Be(MotivoRechazoLoteValidacionInbound.ElementoSinRequisito);
    }
}
