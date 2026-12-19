using CaeManager.Application.Documentos.ValidacionOficial;
using CaeManager.Application.Documentos.ValidacionOficial.Parsers;
using CaeManager.Domain.Documentos;
using FluentAssertions;
using Xunit;

namespace CaeManager.Application.Tests.Documentos.ValidacionOficial;

/// <summary>
/// Los parsers se prueban con plantillas sintéticas calibradas contra
/// documentos reales de gestoría (plan, PR-6) y confirmación directa del
/// usuario sobre el texto exacto del certificado TGSS: el literal de
/// resultado es "El presente certificado tiene carácter POSITIVO/NEGATIVO",
/// la fecha va tras "Información obtenida a", y el CIF aparece como "Código
/// de Empresario" con un prefijo numérico pegado delante (confirmado para
/// TGSS/ITA/RLC/RNT) — <see cref="ParserDocumentoOficialBase.RegexCifComun"/>
/// lo admite y lo descarta. Estos tests fijan la mecánica: extracción,
/// negativo detectado antes que positivo, y campos faltantes como camino a
/// revisión, nunca a auto-validación.
/// </summary>
public class ParsersDocumentoOficialTests
{
    [Theory]
    [InlineData("a 18 de marzo de 20260")]
    [InlineData("Fecha: 18/03/20260")]
    public void Aeat_no_trunca_el_anio_de_emision(string leyenda) =>
        new ParserCorrienteAeat().Extraer(leyenda).FechaEmision.Should().BeNull();

    [Theory]
    [InlineData("1 de enero de 0000")]
    [InlineData("5 de mayo de 20260")]
    [InlineData("123 de junio de 2026")]
    public void Una_fecha_literal_imposible_o_parcial_no_es_fecha_de_emision(string fecha) =>
        ParserDocumentoOficialBase.NormalizarFecha(fecha).Should().BeNull();

    [Theory]
    [InlineData("00/2026")]
    [InlineData("13/2026")]
    [InlineData("2026-13")]
    [InlineData("0000-01")]
    [InlineData("١/2026")]
    public void Un_periodo_invalido_no_puede_originar_una_fecha_de_liquidacion(string periodo) =>
        ParserDocumentoOficialBase.NormalizarPeriodo(periodo).Should().BeNull();

    [Theory]
    [InlineData("1/2026")]
    [InlineData("01 / 2026")]
    [InlineData("2026-1")]
    [InlineData("2026-01")]
    public void Se_conservan_los_formatos_de_periodo_admitidos(string periodo) =>
        ParserDocumentoOficialBase.NormalizarPeriodo(periodo).Should().Be("2026-01");

    [Theory]
    [InlineData("Trabajadores en Alta a fecha 10/03/20260")]
    [InlineData("Trabajadores en Alta a fecha 31/02/2026")]
    public void Ita_no_recorta_ni_corrige_fechas_no_validas(string leyenda)
    {
        var datos = new ParserIta().Extraer($"Código de Empresario: 90B12345678 {leyenda}");

        datos.FechaEmision.Should().BeNull();
        datos.CamposObligatoriosFaltantes.Should().Contain(c => c.Contains("fecha de emisión"));
    }

    [Theory]
    [InlineData("Información obtenida a 1 de enero de 0000")]
    [InlineData("Información obtenida a 5 de mayo de 20260")]
    [InlineData("Información obtenida a 05/05/20260")]
    public void Tgss_envia_a_revision_una_fecha_invalida_aunque_el_resultado_sea_positivo(string leyenda)
    {
        var datos = new ParserCorrienteTgss().Extraer(
            $"Código de Empresario: 90B12345678 {leyenda} El presente certificado tiene carácter POSITIVO");

        datos.ResultadoPositivo.Should().BeTrue();
        datos.FechaEmision.Should().BeNull();
        datos.CamposObligatoriosFaltantes.Should().Contain(c => c.Contains("fecha de emisión"));
    }

    private const string PlantillaTgssPositiva =
        "TESORERÍA GENERAL DE LA SEGURIDAD SOCIAL CERTIFICACIÓN Razón social: CONSTRUCCIONES IBERTEC S.A. " +
        "Código de Empresario: 0B12345678 " +
        "El presente certificado tiene carácter POSITIVO " +
        "Información obtenida a 4 de agosto de 2026 " +
        "Código Electrónico de Autenticidad: ABC123DEF456GHI7";

    [Fact]
    public void Tgss_positivo_extrae_todos_los_campos()
    {
        var extraido = new ParserCorrienteTgss().Extraer(PlantillaTgssPositiva);

        extraido.CamposObligatoriosFaltantes.Should().BeEmpty();
        extraido.ResultadoPositivo.Should().BeTrue();
        extraido.Cif.Should().Be("B12345678");
        extraido.CodigoVerificacion.Should().Be("ABC123DEF456GHI7");
        extraido.FechaEmision.Should().Be(new DateOnly(2026, 8, 4));
    }

    [Fact]
    public void Dos_empresas_distintas_no_se_atribuyen_a_la_primera_encontrada()
    {
        var texto = PlantillaTgssPositiva + " Código de Empresario: 0B87654321";
        var datos = new ParserCorrienteTgss().Extraer(texto);

        datos.Cif.Should().BeNull();
        datos.CamposObligatoriosFaltantes.Should().Contain(c => c.Contains("varios identificadores fiscales"));
    }

    [Fact]
    public void Sin_firma_el_negativo_y_la_identidad_ambigua_preceden_al_motivo_y_sobreviven_al_recorte()
    {
        var texto = PlantillaTgssPositiva.Replace("POSITIVO", "NEGATIVO") + " Código de Empresario: 0B87654321";
        var datos = new ParserCorrienteTgss().Extraer(texto);
        var motivoBase = "El archivo es una reimpresión. " + new string('x', RevisionIaDocumento.LongitudMaximaMotivo);

        var motivo = ValidacionDocumentoOficialService.AnteponerAlertasSinFirma(motivoBase, datos, "B12345678");
        var revision = RevisionIaDocumento.Crear(Guid.NewGuid(), 99, null, null, null, false, motivo);

        revision.Motivo.Should().StartWith($"{MotivosRevisionIa.CertificadoEnNegativo} " +
            "Hay varios identificadores fiscales y se debe comprobar a qué Empresa corresponde el documento. El archivo es una reimpresión.");
    }

    [Fact]
    public void Sin_firma_un_cif_distinto_bloquea_el_lote_incluso_si_se_recorta_el_motivo()
    {
        var datos = new ParserCorrienteTgss().Extraer(PlantillaTgssPositiva);
        var motivo = ValidacionDocumentoOficialService.AnteponerAlertasSinFirma(
            new string('x', RevisionIaDocumento.LongitudMaximaMotivo), datos, "B99999999");
        var revision = RevisionIaDocumento.Crear(Guid.NewGuid(), 0, null, datos.FechaEmision, null, false, motivo);

        revision.TieneAlertaDeterminista.Should().BeTrue();
        revision.Motivo.Should().StartWith(MotivosRevisionIa.CifNoCoincideConElPropietario("B12345678", "B99999999"));
        ValidacionDocumentoOficialService.AnteponerAlertasSinFirma("Sin firma", datos, "b-12345678").Should().Be("Sin firma");
    }

    [Theory]
    [InlineData("Q2827003A")]
    [InlineData("B87654321")]
    public void Un_segundo_nif_sin_etiqueta_no_identifica_por_si_solo_al_organismo_o_la_gestoria(string otroNif)
    {
        var texto = $"EMPRESA EJEMPLO SL 90B12345678 06/2026 Ordinaria {otroNif}";
        foreach (var parser in new ParserDocumentoOficialBase[] { new ParserRnt(), new ParserRlc() })
        {
            var datos = parser.Extraer(texto);
            datos.Cif.Should().BeNull();
            datos.CamposObligatoriosFaltantes.Should().Contain(MotivosRevisionIa.IdentidadFiscalAmbiguaEnLista);
        }
    }

    [Fact]
    public void La_repeticion_del_mismo_identificador_no_es_ambigua()
    {
        var datos = new ParserCorrienteTgss().Extraer(PlantillaTgssPositiva + " CIF: b12345678");
        datos.Cif.Should().Be("B12345678");
        datos.CamposObligatoriosFaltantes.Should().BeEmpty();
    }

    [Theory]
    [InlineData("POSITIVOS")]
    [InlineData("POSITIVO123")]
    [InlineData("NEGATIVOpendiente")]
    public void El_resultado_del_certificado_exige_la_palabra_completa(string valor)
    {
        var datos = new ParserCorrienteTgss().Extraer(PlantillaTgssPositiva.Replace("POSITIVO", valor));
        datos.ResultadoPositivo.Should().BeNull();
        datos.CamposObligatoriosFaltantes.Should().Contain(c => c.Contains("declaración de resultado"));
    }

    [Fact]
    public void Tgss_en_negativo_jamas_da_positivo()
    {
        var texto = PlantillaTgssPositiva.Replace(
            "tiene carácter POSITIVO", "tiene carácter NEGATIVO");

        var extraido = new ParserCorrienteTgss().Extraer(texto);

        extraido.ResultadoPositivo.Should().BeFalse();
    }

    [Fact]
    public void Tgss_sin_cea_lo_declara_faltante()
    {
        var texto = PlantillaTgssPositiva.Replace("Código Electrónico de Autenticidad: ABC123DEF456GHI7", "");

        var extraido = new ParserCorrienteTgss().Extraer(texto);

        extraido.CamposObligatoriosFaltantes.Should().Contain("código de verificación");
    }

    [Fact]
    public void Tgss_admite_fecha_numerica_ademas_de_literal()
    {
        var texto = PlantillaTgssPositiva.Replace(
            "Información obtenida a 4 de agosto de 2026", "Información obtenida a 04/08/2026");

        var extraido = new ParserCorrienteTgss().Extraer(texto);

        extraido.FechaEmision.Should().Be(new DateOnly(2026, 8, 4));
    }

    [Theory]
    [InlineData("ABCDPOSITIVO1234")]
    [InlineData("ABCD-NEGATIVO-1234")]
    [InlineData("POSITIVO-1234")]
    [InlineData("ABCD-NEGATIVO")]
    public void Aeat_no_confunde_un_resultado_incrustado_en_un_codigo_con_una_declaracion(string codigo)
    {
        var datos = new ParserCorrienteAeat().Extraer(
            $"NIF: A87654321 fecha: 15/07/2026 Código Seguro de Verificación: {codigo}");
        datos.CodigoVerificacion.Should().Be(codigo);
        datos.ResultadoPositivo.Should().BeNull();
        datos.CamposObligatoriosFaltantes.Should().Contain(c => c.Contains("declaración de resultado"));
    }

    [Theory]
    [InlineData("POSITIVO CSV: ABCD-NEGATIVO-1234", true)]
    [InlineData("CSV: ABCD-POSITIVO-1234 NEGATIVO", false)]
    [InlineData("POSITIVO -NEGATIVO-", false)]
    public void Aeat_solo_ignora_el_resultado_dentro_del_csv(string texto, bool positivo) =>
        new ParserCorrienteAeat().Extraer(texto).ResultadoPositivo.Should().Be(positivo);

    [Theory]
    [InlineData("NIF: A87654321", "A87654321")]
    [InlineData("", null)]
    [InlineData("NIF: A87654321 CIF: B99999999", null)]
    public void Aeat_solo_cuenta_identificadores_fiscales_fuera_del_csv(string texto, string? cif)
    {
        var datos = new ParserCorrienteAeat().Extraer($"CSV: ABCD-B12345674-1234 {texto}");
        datos.CodigoVerificacion.Should().Be("ABCD-B12345674-1234");
        datos.Cif.Should().Be(cif);
        datos.CamposObligatoriosFaltantes.Any(c => c.Contains("varios identificadores fiscales"))
            .Should().Be(texto.Contains("B99999999"));
    }

    [Fact]
    public void Aeat_la_declaracion_negativa_tiene_prioridad_sobre_la_frase_positiva()
    {
        var datos = new ParserCorrienteAeat().Extraer("La entidad no se encuentra al corriente de sus obligaciones tributarias.");
        datos.ResultadoPositivo.Should().BeFalse();
    }

    [Fact]
    public void Aeat_positivo_extrae_csv_y_resultado()
    {
        var texto =
            "AGENCIA TRIBUTARIA CERTIFICADO NIF: A87654321 la entidad se encuentra al corriente de sus obligaciones tributarias " +
            "fecha: 15/07/2026 Código Seguro de Verificación: XYZ98765ABCD1234";

        var extraido = new ParserCorrienteAeat().Extraer(texto);

        extraido.CamposObligatoriosFaltantes.Should().BeEmpty();
        extraido.ResultadoPositivo.Should().BeTrue();
        extraido.Cif.Should().Be("A87654321");
        extraido.CodigoVerificacion.Should().Be("XYZ98765ABCD1234");
        extraido.FechaEmision.Should().Be(new DateOnly(2026, 7, 15));
    }

    [Fact]
    public void Rnt_extrae_huella_periodo_y_cif_con_prefijo()
    {
        var texto =
            "RELACIÓN NOMINAL DE TRABAJADORES Código de Empresario: 90B12345678 Período de liquidación: 07/2026 " +
            "Huella electrónica: 1A2B3C4D5E6F7G8H9I0J";

        var extraido = new ParserRnt().Extraer(texto);

        extraido.CamposObligatoriosFaltantes.Should().BeEmpty();
        extraido.Periodo.Should().Be("2026-07");
        extraido.CodigoVerificacion.Should().Be("1A2B3C4D5E6F7G8H9I0J");
        // El prefijo "90" nunca se cuela en el CIF extraído.
        extraido.Cif.Should().Be("B12345678");
        extraido.ResultadoPositivo.Should().BeNull("el RNT no declara resultado positivo/negativo");
        // Confirmado por el usuario: el RNT no imprime fecha propia — es el
        // día 1 del mes del periodo de liquidación.
        extraido.FechaEmision.Should().Be(new DateOnly(2026, 7, 1));
    }

    /// <summary>
    /// La forma real de un RNT/RLC de gestoría (calibración con muestras):
    /// documento tabular — etiquetas agrupadas, valores en otra zona, sin
    /// tildes (el extractor las sustituye por otros caracteres) — y el CIF
    /// va con el prefijo numérico pegado, sin ninguna etiqueta cerca. El
    /// periodo sale por forma del valor; el CIF, por forma con prefijo.
    /// </summary>
    [Fact]
    public void Rnt_tabular_sin_tildes_extrae_periodo_y_cif_por_forma()
    {
        var texto =
            "Raz!n social C!digo cuenta cotizaci!n Periodo de liquidaci!n Calificador de la liquidaci!n " +
            "EMPRESA EJEMPLO SL 90B12345678 06/2026 Ordinaria " +
            "Referencia Fecha Hora Huella 999 15/07/2026 08:30";

        var extraido = new ParserRnt().Extraer(texto);

        extraido.CamposObligatoriosFaltantes.Should().BeEmpty();
        extraido.Periodo.Should().Be("2026-06");
        extraido.Cif.Should().Be("B12345678");
        extraido.FechaEmision.Should().Be(new DateOnly(2026, 6, 1));
    }

    [Fact]
    public void El_periodo_por_forma_no_pesca_dentro_de_una_fecha_completa()
    {
        // Solo hay una fecha dd/MM/yyyy — ningún MM/yyyy suelto.
        var texto = "Código de Empresario: 90B12345678 Fecha de control 15/07/2026 sin periodo suelto";

        var extraido = new ParserRlc().Extraer(texto);

        extraido.Periodo.Should().BeNull();
        extraido.CamposObligatoriosFaltantes.Should().Contain("periodo de liquidación");
    }

    /// <summary>
    /// El RLC repitiendo el MISMO periodo en cabecera/pie (patrón real
    /// observado) no debe confundirse con varias liquidaciones distintas.
    /// </summary>
    [Fact]
    public void Rlc_con_el_mismo_periodo_repetido_no_se_marca_como_multiple()
    {
        var texto = "Código de Empresario: 90B12345678 Periodo de liquidación 06/2026 ... " +
            "pie de página Periodo 06/2026 huella electrónica: 1A2B3C4D5E6F7G8H";

        var extraido = new ParserRlc().Extraer(texto);

        extraido.MultiplesLiquidacionesDetectadas.Should().BeFalse();
        extraido.CamposObligatoriosFaltantes.Should().BeEmpty();
    }

    /// <summary>
    /// Confirmado por el usuario: un único archivo de RLC/TC1 + recibo de
    /// pago puede traer varias liquidaciones. Sin muestra real para
    /// calibrar el emparejamiento RLC↔recibo (PR-7), la única garantía
    /// exigible hoy es no auto-validar a ciegas — cae a revisión.
    /// </summary>
    [Fact]
    public void Rlc_con_varios_periodos_distintos_se_marca_como_multiple_y_cae_a_revision()
    {
        var texto = "Código de Empresario: 90B12345678 Periodo de liquidación 06/2026 ... " +
            "otra liquidación Periodo de liquidación 07/2026 huella electrónica: 1A2B3C4D5E6F7G8H";

        var extraido = new ParserRlc().Extraer(texto);

        extraido.MultiplesLiquidacionesDetectadas.Should().BeTrue();
        extraido.CamposObligatoriosFaltantes.Should().Contain(f => f.Contains("varias liquidaciones"));
    }

    /// <summary>El RNT no bundlea periodos (no se ha confirmado ese patrón) — el detector permanece apagado.</summary>
    [Fact]
    public void Rnt_no_activa_la_deteccion_de_multiples_liquidaciones()
    {
        var texto = "Código de Empresario: 90B12345678 Periodo de liquidación 06/2026 ... " +
            "Periodo de liquidación 07/2026";

        var extraido = new ParserRnt().Extraer(texto);

        extraido.MultiplesLiquidacionesDetectadas.Should().BeFalse();
        extraido.Periodo.Should().BeNull();
        extraido.FechaEmision.Should().BeNull();
        extraido.CamposObligatoriosFaltantes.Should().Contain(c => c.Contains("periodo de liquidación ambiguo"));
    }

    [Fact]
    public void Rnt_con_cabeceras_repetidas_del_mismo_mes_conserva_el_periodo()
    {
        var extraido = new ParserRnt().Extraer("CIF: B12345678 Periodo de liquidación 06/2026 Página 2 Periodo de liquidación 6/2026");
        extraido.Periodo.Should().Be("2026-06");
        extraido.FechaEmision.Should().Be(new DateOnly(2026, 6, 1));
        extraido.CamposObligatoriosFaltantes.Should().BeEmpty();
    }

    [Fact]
    public void Rlc_extrae_los_mismos_campos_que_el_rnt()
    {
        var texto =
            "RECIBO DE LIQUIDACIÓN DE COTIZACIONES Código de Empresario: 90B12345678 Período de liquidación: 06/2026 " +
            "Huella electrónica: FFEEDDCCBBAA99887766";

        var extraido = new ParserRlc().Extraer(texto);

        extraido.CamposObligatoriosFaltantes.Should().BeEmpty();
        extraido.Periodo.Should().Be("2026-06");
        extraido.Cif.Should().Be("B12345678");
    }

    [Fact]
    public void Ita_extrae_cif_con_prefijo_y_la_fecha_del_literal_confirmado()
    {
        var extraido = new ParserIta().Extraer(
            "INFORME DE TRABAJADORES EN ALTA a fecha 04 08 2026 Código de Empresario: 90B12345678");

        extraido.CamposObligatoriosFaltantes.Should().BeEmpty();
        extraido.Cif.Should().Be("B12345678");
        extraido.FechaEmision.Should().Be(new DateOnly(2026, 8, 4));
    }

    [Fact]
    public void Ita_tambien_admite_la_fecha_con_barras()
    {
        var extraido = new ParserIta().Extraer(
            "Informe de Trabajadores en Alta a fecha: 04/08/2026 Código de Empresario: 90B12345678");

        extraido.FechaEmision.Should().Be(new DateOnly(2026, 8, 4));
    }

    [Fact]
    public void Ita_sin_cif_ni_fecha_reconocibles_los_declara_faltantes()
    {
        var extraido = new ParserIta().Extraer("INFORME DE TRABAJADORES EN ALTA sin ningún identificador reconocible");

        extraido.CamposObligatoriosFaltantes.Should().Contain("CIF");
        extraido.CamposObligatoriosFaltantes.Should().Contain("fecha de emisión");
        extraido.Cif.Should().BeNull();
    }

    [Theory]
    [InlineData("B-12.345.678", "B12345678")]
    [InlineData("b12345678", "B12345678")]
    [InlineData(" B 12345678 ", "B12345678")]
    public void El_cif_se_normaliza_quitando_separadores(string bruto, string esperado) =>
        ParserDocumentoOficialBase.NormalizarCif(bruto).Should().Be(esperado);

    /// <summary>
    /// Un autónomo extranjero residente puede recibir estos documentos
    /// identificado por su NIE, no por un CIF de entidad — ya posible como
    /// identificación fiscal de la Empresa desde el alta (P1). El prefijo
    /// numérico pegado ("0" en el certificado de corriente) se sigue
    /// descartando igual que con un CIF, misma rama con etiqueta.
    /// </summary>
    [Fact]
    public void Tgss_extrae_un_nie_etiquetado_con_prefijo()
    {
        var texto = PlantillaTgssPositiva.Replace("Código de Empresario: 0B12345678", "Código de Empresario: 0X1234567L");

        var extraido = new ParserCorrienteTgss().Extraer(texto);

        extraido.CamposObligatoriosFaltantes.Should().BeEmpty();
        extraido.Cif.Should().Be("X1234567L");
    }

    /// <summary>
    /// Rama por forma (sin etiqueta cercana, documentos tabulares): admite
    /// solo CIF de entidad, nunca NIE. Es a propósito y sigue siendo una
    /// hipótesis prudente (sin muestra real que la confirme, ver el
    /// comentario de <see cref="ParserDocumentoOficialBase.RegexCifComun"/>):
    /// RNT/RLC son listados de trabajadores, y sin etiqueta que ancle el
    /// valor a "esto es la empresa", un NIE suelto en el texto extraído
    /// tiene más probabilidad de ser el documento de un trabajador de la
    /// lista que el de la propia empresa — cae a revisión en vez de
    /// arriesgar una atribución equivocada.
    /// </summary>
    [Fact]
    public void Rnt_tabular_no_extrae_un_nie_sin_etiqueta_y_cae_a_revision()
    {
        var texto =
            "Raz!n social C!digo cuenta cotizaci!n Periodo de liquidaci!n Calificador de la liquidaci!n " +
            "EMPRESA EJEMPLO SL X1234567L 06/2026 Ordinaria " +
            "Referencia Fecha Hora Huella 999 15/07/2026 08:30";

        var extraido = new ParserRnt().Extraer(texto);

        extraido.Cif.Should().BeNull();
        extraido.CamposObligatoriosFaltantes.Should().Contain("CIF");
    }

    /// <summary>
    /// El lookahead negativo <c>(?![A-Z0-9])</c> protege la alternativa NIE
    /// igual que ya protegía CIF y DNI: un carácter alfanumérico pegado
    /// detrás (p. ej. una huella o un CCC sin separador) invalida la
    /// coincidencia entera, no la recorta.
    /// </summary>
    [Fact]
    public void Un_nie_con_un_caracter_alfanumerico_pegado_detras_no_se_extrae()
    {
        var texto = "Código de Empresario: 0X1234567LZ Periodo de liquidación: 06/2026";

        var extraido = new ParserRnt().Extraer(texto);

        extraido.Cif.Should().BeNull();
        extraido.CamposObligatoriosFaltantes.Should().Contain("CIF");
    }

    [Theory]
    [InlineData("04/08/2026", 2026, 8, 4)]
    [InlineData("4-8-2026", 2026, 8, 4)]
    [InlineData("4 de agosto de 2026", 2026, 8, 4)]
    public void Las_fechas_es_es_se_normalizan(string bruto, int anio, int mes, int dia) =>
        ParserDocumentoOficialBase.NormalizarFecha(bruto).Should().Be(new DateOnly(anio, mes, dia));

    [Fact]
    public void Un_texto_ajeno_al_perfil_declara_faltantes_y_nunca_extrae_de_mas()
    {
        var extraido = new ParserCorrienteTgss().Extraer("Factura de suministros de julio, total 1.200 EUR");

        extraido.CamposObligatoriosFaltantes.Should().NotBeEmpty();
        extraido.ResultadoPositivo.Should().BeNull();
        extraido.Cif.Should().BeNull();
    }

    /// <summary>
    /// Auditoría de seguridad del módulo (2026-08-30): una fecha imposible
    /// (31 de febrero) se rechaza en vez de corregirse en silencio al último
    /// día del mes — corregirla inventaría una fecha que el documento no dice.
    /// </summary>
    [Theory]
    [InlineData("31 de febrero de 2026")]
    [InlineData("30 de febrero de 2026")]
    [InlineData("32 de enero de 2026")]
    public void Una_fecha_imposible_no_se_corrige_en_silencio(string bruto) =>
        ParserDocumentoOficialBase.NormalizarFecha(bruto).Should().BeNull();

    /// <summary>
    /// Un documento con fecha imposible en el ancla obligatoria cae a
    /// revisión (campo obligatorio sin reconocer), nunca a auto-validación
    /// con una fecha inventada.
    /// </summary>
    [Fact]
    public void Tgss_con_fecha_imposible_cae_a_revision()
    {
        var texto = PlantillaTgssPositiva.Replace(
            "Información obtenida a 4 de agosto de 2026", "Información obtenida a 31 de febrero de 2026");

        var extraido = new ParserCorrienteTgss().Extraer(texto);

        extraido.CamposObligatoriosFaltantes.Should().Contain(f => f.Contains("fecha"));
        extraido.FechaEmision.Should().BeNull();
    }
}
