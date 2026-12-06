using CaeManager.Domain.Comunicaciones;
using CaeManager.Domain.Documentos;
using FluentAssertions;

namespace CaeManager.Domain.Tests.Comunicaciones;

public class ParserRechazoEGestionaTests
{
    private const string Cuerpo = "Documento: A1\nTrabajador: Persona de prueba 01\nCentro: Centro simulado 01\nMotivo: corresponde a otro empleado";

    [Theory]
    [InlineData("\n", "")]
    [InlineData("\r\n", ".")]
    public void Extrae_los_campos_del_texto_plano_con_espacios_lineas_en_blanco_y_firma(string salto, string punto)
    {
        var motivoLiteral = "Corresponde a otro empleado" + punto;
        var cuerpo = string.Join(salto, "", "  Documento :  A1  ", "", "\tTrabajador:Persona de prueba 01\t",
            "  Centro : Centro simulado 01 ", $"  Motivo :  {motivoLiteral}  ", "", "Atentamente,", "Equipo: eGestiona", "");

        var rechazo = ParserRechazoEGestiona.Analizar(cuerpo);

        rechazo.Should().Be(new RechazoEGestiona("A1", TipoEntidadRechazoEGestiona.Trabajador, "Persona de prueba 01",
            "Centro simulado 01", motivoLiteral, CausaRechazoAcreditacion.DocumentoEquivocado));
    }

    [Fact]
    public void Identifica_empresa_y_firma_ausente_aunque_el_correo_no_indique_centro()
    {
        const string cuerpo = "Documento: Certificado de prueba\nEmpresa: Empresa simulada 01\nMotivo: sin firma";

        var rechazo = ParserRechazoEGestiona.Analizar(cuerpo);

        rechazo.Should().Be(new RechazoEGestiona("Certificado de prueba", TipoEntidadRechazoEGestiona.Empresa,
            "Empresa simulada 01", null, "sin firma", CausaRechazoAcreditacion.FaltaFirmaOSello));
    }

    [Fact]
    public void Conserva_un_motivo_sin_equivalencia_en_el_diccionario()
    {
        const string motivo = "Observación del piloto: sólo cubre la grúa";
        var cuerpo = Cuerpo.Replace("corresponde a otro empleado", motivo);

        var rechazo = ParserRechazoEGestiona.Analizar(cuerpo);

        rechazo.Should().Be(new RechazoEGestiona("A1", TipoEntidadRechazoEGestiona.Trabajador, "Persona de prueba 01",
            "Centro simulado 01", motivo, null));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("Trabajador: Persona de prueba 01\nMotivo: sin firma")]
    [InlineData("Documento: A1\nCentro: Centro simulado 01\nMotivo: sin firma")]
    [InlineData("Documento: A1\nTrabajador: Persona de prueba 01\nAtentamente")]
    [InlineData("Documento: \nTrabajador: Persona de prueba 01\nMotivo: sin firma")]
    [InlineData("Documento: A1\nTrabajador: Persona de prueba 01\nCentro:  \nMotivo: sin firma")]
    [InlineData("Documento: A1\nTrabajador: Persona de prueba 01\nMotivo:  ")]
    [InlineData("Documento: A1\nTrabajador: Persona de prueba 01\nMotivo: .")]
    [InlineData(Cuerpo + "\n" + Cuerpo)]
    public void Descarta_cuerpos_con_campos_obligatorios_ausentes_vacios_o_repetidos(string? cuerpo)
    {
        ParserRechazoEGestiona.Analizar(cuerpo).Should().BeNull();
    }
}
