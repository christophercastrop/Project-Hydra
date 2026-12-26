using CaeManager.Domain.Documentos;
using FluentAssertions;
using Xunit;

namespace CaeManager.Domain.Tests.Documentos;

public class MotivosRevisionIaTests
{
    [Fact]
    public void Una_reimpresion_negativa_ambigua_no_oculta_el_cif_ni_la_firma_de_lecturas_anteriores()
    {
        var cif = MotivosRevisionIa.CifNoCoincideConElPropietario("B99999999", "B12345674");
        var revision = RevisionIaDocumento.Crear(Guid.NewGuid(), 0, null, null, null, null,
            $"{cif} {MotivosRevisionIa.FirmaNoCuadraConElContenido}");
        revision.IncorporarAlertaOficial(MotivosRevisionIa.IdentidadFiscalAmbiguaEnLista);
        var reimpresion = $"{MotivosRevisionIa.CertificadoEnNegativo} {MotivosRevisionIa.IdentidadFiscalAmbigua} " +
            "El archivo es una reimpresión o escaneo (imprimir a PDF destruye la firma digital) — pide el original descargado de la Sede.";

        $"{reimpresion} {revision.Motivo}".Length.Should().Be(575);
        revision.IncorporarAlertaOficial(reimpresion);
        var motivo = revision.Motivo;
        revision.IncorporarAlertaOficial(reimpresion);

        revision.Motivo.Should().Be(motivo).And.Contain(cif).And.Contain(MotivosRevisionIa.FirmaNoCuadraConElContenido)
            .And.Contain(MotivosRevisionIa.CertificadoEnNegativo).And.Contain(MotivosRevisionIa.IdentidadFiscalAmbigua)
            .And.Contain(MotivosRevisionIa.IdentidadFiscalAmbiguaEnLista);
        revision.Motivo.Length.Should().BeLessThanOrEqualTo(500);
    }

    [Fact]
    public void Si_ni_las_alertas_caben_se_conservan_sus_avisos_breves_incluso_en_el_siguiente_reproceso()
    {
        var revision = RevisionIaDocumento.Crear(Guid.NewGuid(), 0, null, null, null, null,
            string.Join(" ", MotivosRevisionIa.SinContraste, MotivosRevisionIa.TextoDirigidoAlLector,
                MotivosRevisionIa.NoAptoORestriccion, MotivosRevisionIa.FechaEmisionNoEscrita, MotivosRevisionIa.TitularNoLeido));
        revision.IncorporarAlertaOficial($"{MotivosRevisionIa.FirmaNoCuadraConElContenido} {MotivosRevisionIa.CertificadoEnNegativo}");
        revision.IncorporarAlertaOficial(MotivosRevisionIa.IdentidadFiscalAmbigua);

        revision.TieneAlertaDeterminista.Should().BeTrue();
        revision.Motivo.Length.Should().BeLessThanOrEqualTo(500);
        revision.Motivo.Should().Contain("[Sin contraste]").And.Contain("[Texto dirigido al lector]")
            .And.Contain("[No apto o restricción]").And.Contain("[Fecha no escrita]").And.Contain("[Nombre no leído]")
            .And.Contain("[Firma alterada]").And.Contain("[Certificado negativo]").And.Contain("varios identificadores fiscales");
    }

    [Fact]
    public void El_recorte_conserva_la_lectura_parcial_previa_y_el_negativo_nuevo()
    {
        var parcial = MotivosRevisionIa.LecturaParcial(2);
        var previo = MotivosRevisionIa.SinContraste.PadRight(350, 'x') + parcial;
        var revision = RevisionIaDocumento.Crear(Guid.NewGuid(), 90, null, null, null, null, previo);
        var oficial = MotivosRevisionIa.CertificadoEnNegativo + new string('y', 170);

        revision.IncorporarAlertaOficial(oficial);
        var motivo = revision.Motivo;
        revision.IncorporarAlertaOficial(oficial);

        revision.Motivo.Should().Be(motivo).And.StartWith(oficial).And.Contain(MotivosRevisionIa.SinContraste).And.Contain(parcial);
        revision.Motivo.Length.Should().BeLessThanOrEqualTo(RevisionIaDocumento.LongitudMaximaMotivo);
    }

    [Fact]
    public void El_recorte_conserva_los_dos_cif_del_cotejo_previo()
    {
        var discrepancia = MotivosRevisionIa.CifNoCoincideConElPropietario("B99999999", "B12345674");
        var revision = RevisionIaDocumento.Crear(Guid.NewGuid(), 0, null, null, null, null, new string('x', 400) + discrepancia);
        revision.IncorporarAlertaOficial(MotivosRevisionIa.CertificadoEnNegativo);
        revision.Motivo.Should().StartWith(MotivosRevisionIa.CertificadoEnNegativo).And.Contain(discrepancia);
    }

    [Theory]
    [InlineData(0, true)]
    [InlineData(1, false)]
    public void Un_reproceso_con_otra_emision_retira_el_vencimiento_leido_con_la_anterior(int dias, bool seConserva)
    {
        var emision = new DateOnly(2026, 8, 4);
        var vencimiento = emision.AddMonths(6);
        var revision = RevisionIaDocumento.Crear(Guid.NewGuid(), 0, null, emision, vencimiento, null, "Sin firma");

        revision.ActualizarLecturaOficial("Sin firma", emision.AddDays(dias));

        revision.FechaVencimientoDetectada.Should().Be(seConserva ? vencimiento : null);
    }

    [Fact]
    public void Un_reproceso_sin_alerta_sustituye_o_retira_la_fecha_y_respeta_la_revision_resuelta()
    {
        var fecha = new DateOnly(2026, 8, 4);
        var revision = RevisionIaDocumento.Crear(Guid.NewGuid(), 0, null, fecha, null, null, MotivosRevisionIa.CertificadoEnNegativo);
        revision.ActualizarLecturaOficial("Sin firma", fecha.AddDays(1));
        revision.FechaEmisionDetectada.Should().Be(fecha.AddDays(1));
        revision.ActualizarLecturaOficial("Sin fecha", null);
        revision.FechaEmisionDetectada.Should().BeNull();
        revision.Motivo.Should().Be(MotivosRevisionIa.CertificadoEnNegativo);
        revision.Resolver();
        revision.ActualizarLecturaOficial(MotivosRevisionIa.IdentidadFiscalAmbigua, fecha);
        revision.FechaEmisionDetectada.Should().BeNull();
        revision.Motivo.Should().Be(MotivosRevisionIa.CertificadoEnNegativo);
    }

    [Theory]
    [InlineData(MotivosRevisionIa.SinContraste)]
    [InlineData(MotivosRevisionIa.TextoDirigidoAlLector)]
    [InlineData(MotivosRevisionIa.NoAptoORestriccion)]
    [InlineData(MotivosRevisionIa.FechaEmisionNoEscrita)]
    [InlineData(MotivosRevisionIa.FirmaNoCuadraConElContenido)]
    [InlineData(MotivosRevisionIa.CertificadoEnNegativo)]
    [InlineData(MotivosRevisionIa.IdentidadFiscalAmbigua)]
    [InlineData(MotivosRevisionIa.IdentidadFiscalAmbiguaEnLista)]
    [InlineData(MotivosRevisionIa.TitularNoCoincide)]
    [InlineData(MotivosRevisionIa.TitularNoLeido)]
    [InlineData(MotivosRevisionIa.EmpleadorNoCoincide)]
    [InlineData("[Empleador no coincide]")]
    [InlineData(MotivosRevisionIa.TipoNoCoincide)]
    [InlineData(MotivosRevisionIa.TipoNoLeido)]
    [InlineData(MotivosRevisionIa.FechaIntroducidaNoCoincide)]
    [InlineData(MotivosRevisionIa.SinEvidenciaDeFirma)]
    public void Cada_alerta_se_reconoce_tambien_entre_otros_motivos(string alerta)
    {
        Revision(alerta).TieneAlertaDeterminista.Should().BeTrue();
        Revision($"Confianza baja (62%); {alerta}; No se pudo verificar la fecha de emisión en el documento").TieneAlertaDeterminista.Should().BeTrue();
    }

    /// <summary>
    /// La marca de titular cotejado no es una alerta, y ni ella está dentro de la alerta de titular ni al revés: si una
    /// contuviera a la otra, una revisión con alerta de titular pasaría por cotejada.
    /// </summary>
    [Fact]
    public void La_marca_de_titular_cotejado_no_es_alerta_ni_se_confunde_con_la_alerta_de_titular()
    {
        Revision($"Propuesta lista para confirmación humana; {MotivosRevisionIa.TitularCotejado}").TieneAlertaDeterminista.Should().BeFalse();
        Revision(MotivosRevisionIa.TitularCotejado).TieneTitularCotejado.Should().BeTrue();
        Revision(MotivosRevisionIa.TitularNoCoincide).TieneTitularCotejado.Should().BeFalse();
        Revision(MotivosRevisionIa.TitularNoLeido).TieneTitularCotejado.Should().BeFalse();
        Revision("Propuesta lista para confirmación humana").TieneTitularCotejado.Should().BeFalse();
        MotivosRevisionIa.Alertas.Should().NotContain(alerta => alerta.Contains(MotivosRevisionIa.TitularCotejado) || MotivosRevisionIa.TitularCotejado.Contains(alerta));
    }

    /// <summary>La marca persistida, escrita a mano por lo mismo que <see cref="Literales"/>.</summary>
    [Fact]
    public void La_marca_persistida_de_titular_cotejado_se_reconoce() =>
        Revision("Propuesta lista para confirmación humana; El nombre leído en el documento es el del Trabajador")
            .TieneTitularCotejado.Should().BeTrue();

    /// <summary>
    /// Los textos tal como quedan en la columna, escritos a mano y no con las constantes: una revisión pendiente lleva el
    /// texto de cuando se creó, de modo que retocar una constante la sacaría del catálogo sin que cambie ningún test que
    /// use la misma constante a los dos lados.
    /// </summary>
    private static readonly string[] Literales =
    [
        "No se pudo contrastar la lectura automática con el texto del documento",
        "El documento contiene texto dirigido al sistema de lectura automática (posible manipulación)",
        "El documento menciona «no apto» o una restricción: lo tiene que decidir una persona",
        "La fecha de emisión que dice haber leído la IA no aparece escrita en el documento",
        "La firma digital no cuadra con el contenido: el documento fue alterado después de firmarse.",
        "El certificado está emitido EN NEGATIVO — declara que la empresa no está al corriente.",
        "Hay varios identificadores fiscales y se debe comprobar a qué Empresa corresponde el documento.",
        "hay varios identificadores fiscales y se debe comprobar a qué Empresa corresponde el documento",
        "El CIF del documento (B99999999) no coincide con el del propietario (B12345674).",
        "Lectura parcial: 26 página(s) sin leer; un «no apto», una restricción o un dato que figure solo en ellas no se habrá detectado",
        "El nombre leído en el documento no es el del Trabajador",
        "No se leyó en el documento el nombre de la persona a la que se refiere",
        "El empleador leído no es el del Trabajador",
        "El tipo detectado no coincide con el nombre ni los alias del tipo de documento",
        "No se pudo determinar el tipo real del documento",
        "La fecha de emisión introducida no coincide con la detectada en el documento",
        "No hay evidencia de firma en el documento",
    ];

    public static TheoryData<string> LiteralesPersistidos() => new(Literales);

    [Theory]
    [MemberData(nameof(LiteralesPersistidos))]
    public void Una_revision_con_el_literal_persistido_tiene_alerta(string literal) =>
        Revision(literal).TieneAlertaDeterminista.Should().BeTrue();

    [Fact]
    public void Lo_que_se_escribe_hoy_es_exactamente_el_literal_persistido()
    {
        Literales.Should().Contain(MotivosRevisionIa.CifNoCoincideConElPropietario("B99999999", "B12345674"));
        Literales.Should().Contain(MotivosRevisionIa.LecturaParcial(26));
    }

    [Fact]
    public void Cada_alerta_del_catalogo_tiene_su_literal_persistido()
    {
        Literales.Should().HaveSameCount(MotivosRevisionIa.Alertas);
        MotivosRevisionIa.Alertas.Should().OnlyContain(alerta => Literales.Count(l => l.Contains(alerta, StringComparison.Ordinal)) == 1);
    }

    [Fact]
    public void La_lectura_parcial_se_reconoce_sea_cual_sea_el_numero_de_paginas()
    {
        Revision(MotivosRevisionIa.LecturaParcial(1)).TieneAlertaDeterminista.Should().BeTrue();
        Revision(MotivosRevisionIa.LecturaParcial(450)).TieneAlertaDeterminista.Should().BeTrue();
    }

    [Theory]
    [InlineData("Propuesta lista para confirmación humana")]
    [InlineData("Confianza baja (62%)")]
    [InlineData("No se pudo verificar la fecha de emisión en el documento")]
    [InlineData("El nombre leído en el documento es el del Trabajador")]
    [InlineData("La fecha de emisión introducida no coincide con la del documento.")]
    [InlineData("El documento no trae un CIF legible con el que cotejar la identidad del propietario.")]
    [InlineData("El propietario del documento no tiene CIF registrado en la plataforma.")]
    [InlineData("La firma es íntegra pero su emisor no es una CA reconocida de la Administración.")]
    [InlineData("La firma no cubre el documento completo.")]
    [InlineData("El documento no está firmado digitalmente.")]
    public void Un_motivo_que_no_es_alerta_no_marca_la_revision(string motivo) =>
        Revision(motivo).TieneAlertaDeterminista.Should().BeFalse();

    private static RevisionIaDocumento Revision(string motivo) =>
        RevisionIaDocumento.Crear(Guid.NewGuid(), 99, "Formación", new DateOnly(2026, 2, 10), null, true, motivo);
}
