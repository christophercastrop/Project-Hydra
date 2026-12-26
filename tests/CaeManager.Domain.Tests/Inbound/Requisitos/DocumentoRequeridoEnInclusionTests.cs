using CaeManager.Domain.Common;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Inbound.Requisitos;
using CaeManager.Domain.Trabajadores;
using FluentAssertions;

namespace CaeManager.Domain.Tests.Inbound.Requisitos;

/// <summary>Desde cuándo cuenta lo aceptado en una inclusión que pide un documento específico (CA-16).</summary>
public class DocumentoRequeridoEnInclusionTests
{
    private const AmbitoDocumentoRequisito General = AmbitoDocumentoRequisito.GeneralTec;
    private const AmbitoDocumentoRequisito DelCentro = AmbitoDocumentoRequisito.EspecificoCentro;

    private static readonly Guid Contrato = Guid.NewGuid();
    private static readonly Guid Autor = Guid.NewGuid();
    private readonly TipoDocumento _tipo = new("Evaluación de riesgos", 12, aplicaVencimientoAutomatico: true, orden: 1,
        AmbitoAplicacion.Trabajador, sensibilidad: SensibilidadDocumental.DatosPersonales);
    private readonly List<AjusteRequisitoContrato> _ajustes = [];

    public DocumentoRequeridoEnInclusionTests() => _tipo.EstablecerGrupo(GrupoTipoDocumento.HabilitacionesYOficios);

    [Fact]
    public void Una_inclusion_general_no_tiene_corte()
    {
        Incluir(DelCentro, desde: 1, hasta: 5);
        Incluir(General, desde: 6);

        CorteEl(17).Should().BeNull();
    }

    [Fact]
    public void Editar_otros_valores_no_mueve_el_corte()
    {
        Incluir(General, desde: 1, hasta: 5);
        Incluir(DelCentro, desde: 6, hasta: 9, alta: 5);
        Incluir(DelCentro, desde: 10, hasta: 12, alta: 9);
        Incluir(DelCentro, desde: 13, alta: 12);

        CorteEl(17).Should().Be(ComienzoDel(6));
    }

    [Fact]
    public void Un_hueco_no_oculta_la_exigencia_general_anterior()
    {
        // La última se dio de alta el día 2, con la general todavía vigente: su alta no basta como corte.
        Incluir(DelCentro, desde: 15, alta: 2);
        Incluir(General, desde: 1, hasta: 8);
        Incluir(DelCentro, desde: 9, hasta: 11, alta: 8);

        CorteEl(17).Should().Be(ComienzoDel(9));
    }

    [Fact]
    public void Tras_un_hueco_cuenta_el_alta_de_la_ultima_si_es_posterior()
    {
        Incluir(General, desde: 1, hasta: 3);
        Incluir(DelCentro, desde: 4, hasta: 8, alta: 3);
        Incluir(DelCentro, desde: 15, alta: 12);

        CorteEl(17).Should().Be(AltaDel(12));
    }

    [Fact]
    public void Una_general_intercalada_reinicia_el_corte()
    {
        Incluir(DelCentro, desde: 1, hasta: 5);
        Incluir(General, desde: 6, hasta: 9, alta: 5);
        Incluir(DelCentro, desde: 10, alta: 9);

        CorteEl(17).Should().Be(ComienzoDel(10));
    }

    [Fact]
    public void Una_anulada_no_cuenta()
    {
        Incluir(DelCentro, desde: 1, hasta: 9);
        Incluir(General, desde: 10, hasta: 12, alta: 9)
            .Anular("Se pidió por error", Autor, DiaDeNegocio.EnUtc(Dia(9), new TimeOnly(9, 0)));
        Incluir(DelCentro, desde: 10, alta: 9);

        CorteEl(17).Should().Be(AltaDel(1));
    }

    [Fact]
    public void Solo_empieza_a_pedirse_entre_dos_momentos_si_el_corte_cae_entre_ellos()
    {
        Incluir(General, desde: 1, hasta: 9);
        Incluir(DelCentro, desde: 10, hasta: 20, alta: 9);
        bool Entre(int desde, int hasta, Guid? tipo = null) => ResolucionRequisitosPorCapas.EmpezoAPedirseEspecifico(
            _ajustes, tipo ?? _tipo.Id, AltaDel(desde), AltaDel(hasta));

        Entre(8, 11).Should().BeTrue();
        Entre(7, 9).Should().BeFalse("aún no ha empezado");
        Entre(10, 12).Should().BeFalse("ya se pedía");
        Entre(8, 21).Should().BeFalse("ya no se pide");
        Entre(8, 11, Guid.NewGuid()).Should().BeFalse("es otro tipo de documento");
    }

    private static DateOnly Dia(int dia) => new(2026, 11, dia);

    private static DateTime ComienzoDel(int dia) => DiaDeNegocio.InicioEnUtc(Dia(dia));

    private static DateTime AltaDel(int dia) => DiaDeNegocio.EnUtc(Dia(dia), new TimeOnly(8, 0));

    private DateTime? CorteEl(int dia) => ResolucionRequisitosPorCapas.Resolver(
            [], Contrato, null, [], [], _ajustes, EntidadRequisito.Trabajador, Guid.NewGuid(), null, Dia(dia))
        .Should().ContainSingle().Subject.Niveles.Should().ContainSingle().Subject.AceptadaDesdeUtc;

    private AjusteRequisitoContrato Incluir(AmbitoDocumentoRequisito ambito, int desde, int? hasta = null, int? alta = null)
    {
        var ajuste = AjusteRequisitoContrato.Incluir(Contrato, _tipo,
            new AtributosInclusionRequisito(ModoVigenciaRequisito.SinVencimiento, null, null, true, TiposContratacion.Todos, false, null, ambito),
            "Lo pide la dirección de la obra", Autor, Dia(desde), hasta is { } fin ? Dia(fin) : null, Dia(alta ?? desde));
        typeof(AjusteRequisitoContrato).GetProperty(nameof(AjusteRequisitoContrato.CreadoEnUtc))!.SetValue(ajuste, AltaDel(alta ?? desde));
        _ajustes.Add(ajuste);
        return ajuste;
    }
}
