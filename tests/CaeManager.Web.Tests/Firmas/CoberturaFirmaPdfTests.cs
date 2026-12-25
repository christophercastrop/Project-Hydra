using System.Text;
using CaeManager.Infrastructure.Firmas;
using FluentAssertions;

namespace CaeManager.Web.Tests.Firmas;

/// <summary>Archivo de 1000 bytes con el /Contents entre el 400 y el 600: el cálculo se prueba solo con números.</summary>
public class CoberturaFirmaPdfTests
{
    [Theory]
    // Correcto.
    [InlineData(0, 400, 600, 400, nameof(AlcanceFirmaPdf.DocumentoCompleto))]
    // Exacto, pero con contenido añadido después: firma anterior de una serie.
    [InlineData(0, 400, 600, 399, nameof(AlcanceFirmaPdf.HastaUnaRevisionAnterior))]
    [InlineData(0, 400, 600, 0, nameof(AlcanceFirmaPdf.HastaUnaRevisionAnterior))]
    // Desplazado: no empieza en el primer byte.
    [InlineData(1, 399, 600, 400, nameof(AlcanceFirmaPdf.Incorrecto))]
    [InlineData(400, 0, 600, 400, nameof(AlcanceFirmaPdf.Incorrecto))]
    // Hueco mayor que el /Contents, por delante y por detrás.
    [InlineData(0, 399, 600, 400, nameof(AlcanceFirmaPdf.Incorrecto))]
    [InlineData(0, 400, 601, 399, nameof(AlcanceFirmaPdf.Incorrecto))]
    // Hueco menor y hueco en otro sitio.
    [InlineData(0, 401, 600, 400, nameof(AlcanceFirmaPdf.Incorrecto))]
    [InlineData(0, 100, 300, 700, nameof(AlcanceFirmaPdf.Incorrecto))]
    // Fuera del archivo, negativo y con enteros que desbordarían en 32 bits.
    [InlineData(0, 400, 600, 401, nameof(AlcanceFirmaPdf.Incorrecto))]
    [InlineData(0, 400, 600, -1, nameof(AlcanceFirmaPdf.Incorrecto))]
    [InlineData(0, 400, 600, int.MaxValue, nameof(AlcanceFirmaPdf.Incorrecto))]
    public void El_alcance_exige_inicio_final_y_hueco_exactos(
        int inicio1, int longitud1, int inicio2, int longitud2, string esperado) =>
        CoberturaFirmaPdf.Calcular(1000, [inicio1, longitud1, inicio2, longitud2], (400, 600))
            .ToString().Should().Be(esperado);

    [Fact]
    public void Sin_localizar_el_Contents_o_sin_cuatro_enteros_no_se_afirma_cobertura()
    {
        CoberturaFirmaPdf.Calcular(1000, [0, 400, 600, 400], null).Should().Be(AlcanceFirmaPdf.Incorrecto);
        CoberturaFirmaPdf.Calcular(1000, [0, 400, 600], (400, 600)).Should().Be(AlcanceFirmaPdf.Incorrecto);
        CoberturaFirmaPdf.Calcular(1000, [], (400, 600)).Should().Be(AlcanceFirmaPdf.Incorrecto);
    }

    [Theory]
    [InlineData("7 0 obj\n<</Type/Sig/Contents<30AB00>/ByteRange[0 1 2 3]>>\nendobj", false, "<30AB00>")]
    [InlineData("7 0 obj <</P 5 0 R /Reason(a \\) /Contents <00>) /X<</Contents<11>>> /Contents % nota\n <30AB>>>", false, "<30AB>")]
    [InlineData("9 0 obj <</FT/Sig /Contents<22> /V <</Contents <30AB>>> >>", true, "<30AB>")]
    [InlineData("7 0 obj <</Contents<30AB>/Contents<30AC>>>", false, null)]
    [InlineData("7 0 obj <</Contents(texto)>>", false, null)]
    [InlineData("7 0 obj <</Contents<30AB>", false, null)]
    [InlineData("9 0 obj <</FT/Sig /Contents<22> /V 7 0 R>>", true, null)]
    public void El_Contents_se_localiza_en_el_propio_diccionario_de_firma(
        string objeto, bool dentroDelCampo, string? esperado)
    {
        const string prefijo = "%PDF-1.7\n";
        var pdf = Encoding.ASCII.GetBytes(prefijo + objeto);

        var posicion = LocalizadorContentsFirmaPdf.Localizar(pdf, prefijo.Length, dentroDelCampo);

        var literal = posicion is { } p ? Encoding.ASCII.GetString(pdf, p.Inicio, p.Fin - p.Inicio) : null;
        literal.Should().Be(esperado);
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(5000)]
    public void Una_posicion_fuera_del_archivo_no_localiza_nada(long posicion) =>
        LocalizadorContentsFirmaPdf.Localizar("7 0 obj <</Contents<30>>>"u8.ToArray(), posicion, false)
            .Should().BeNull();
}
