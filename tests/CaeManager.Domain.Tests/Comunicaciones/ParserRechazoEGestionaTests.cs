using CaeManager.Domain.Comunicaciones;
using CaeManager.Domain.Documentos;
using FluentAssertions;

namespace CaeManager.Domain.Tests.Comunicaciones;

public class ParserRechazoEGestionaTests
{
    private const string Asunto = "Documento rechazado";
    private const string Cuerpo = "Documento: A1\nTrabajador: Persona de prueba 01\nCentro: Centro simulado 01\nMotivo: corresponde a otro empleado";

    [Theory]
    [InlineData("\n")]
    [InlineData("\r\n")]
    public void Extrae_documento_trabajador_centro_y_motivo_literal(string salto)
    {
        const string motivoLiteral = "Corresponde a otro empleado  ";
        var cuerpo = Cuerpo.Replace("corresponde a otro empleado", motivoLiteral).Replace("\n", salto) + salto;

        var rechazo = ParserRechazoEGestiona.Analizar(Asunto, cuerpo);

        rechazo.Should().Be(new RechazoEGestiona("A1", TipoEntidadRechazoEGestiona.Trabajador, "Persona de prueba 01",
            "Centro simulado 01", motivoLiteral, CausaRechazoAcreditacion.DocumentoEquivocado));
    }

    [Fact]
    public void Identifica_empresa_y_firma_ausente_aunque_el_correo_no_indique_centro()
    {
        const string cuerpo = "Documento: Certificado de prueba\nEmpresa: Empresa simulada 01\nMotivo: sin firma";

        var rechazo = ParserRechazoEGestiona.Analizar(Asunto, cuerpo);

        rechazo.Should().Be(new RechazoEGestiona("Certificado de prueba", TipoEntidadRechazoEGestiona.Empresa,
            "Empresa simulada 01", null, "sin firma", CausaRechazoAcreditacion.FaltaFirmaOSello));
    }

    [Fact]
    public void Conserva_un_motivo_sin_equivalencia_en_el_diccionario()
    {
        const string motivo = "Observación del piloto: sólo cubre la grúa";
        var cuerpo = Cuerpo.Replace("corresponde a otro empleado", motivo);

        var rechazo = ParserRechazoEGestiona.Analizar(Asunto, cuerpo);

        rechazo.Should().Be(new RechazoEGestiona("A1", TipoEntidadRechazoEGestiona.Trabajador, "Persona de prueba 01",
            "Centro simulado 01", motivo, null));
    }

    [Theory]
    [InlineData("Resumen de documentación", Cuerpo)]
    [InlineData("RE: Documento rechazado", Cuerpo)]
    [InlineData(Asunto, null)]
    [InlineData(Asunto, "Documento: A1\nCentro: Centro simulado 01\nMotivo: sin firma")]
    [InlineData(Asunto, "Documento: \nTrabajador: Persona de prueba 01\nMotivo: sin firma")]
    [InlineData(Asunto, "Documento: A1\nTrabajador: Persona de prueba 01\nMotivo:  ")]
    [InlineData(Asunto, Cuerpo + "\n" + Cuerpo)]
    public void Descarta_asuntos_ajenos_y_cuerpos_fuera_de_la_plantilla(string asunto, string? cuerpo)
    {
        ParserRechazoEGestiona.Analizar(asunto, cuerpo).Should().BeNull();
    }
}
