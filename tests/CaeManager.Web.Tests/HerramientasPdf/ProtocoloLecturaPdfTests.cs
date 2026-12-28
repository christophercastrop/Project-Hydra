using CaeManager.Application.Common;
using CaeManager.Application.Trabajadores.Extraccion;
using CaeManager.Domain.Common;
using CaeManager.Infrastructure.Firmas;
using CaeManager.Infrastructure.HerramientasPdf;
using FluentAssertions;
using Xunit;

namespace CaeManager.Web.Tests.HerramientasPdf;

/// <summary>Las respuestas del proceso aparte a una lectura: llega lo que salió, y lo que no cuadra no se acepta.</summary>
public class ProtocoloLecturaPdfTests
{
    private const int LongitudPdf = 100;

    private static readonly IReadOnlyList<string> Textos = ["Primera, con ñ y €", "", "suelto \uD800 y\0nulo"];

    private static readonly IReadOnlyList<PaginaPdf> Palabras =
    [
        new(1, [new PalabraPdf("Ana", 1.5, 2.5, 3.5, 4.5), new PalabraPdf("Pérez", -1, 0, double.NaN, 7)], 0.25, 3),
        new(2, [], 1, 0),
    ];

    private static readonly IReadOnlyList<FirmaSituadaPdf> Firmas =
    [
        new([0, 10, 20, 80], [1, 2, 3], "/ETSI.CAdES.detached", AlcanceFirmaPdf.HastaUnaRevisionAnterior),
        new([], null, "", AlcanceFirmaPdf.DocumentoCompleto),
    ];

    private static byte[] Bytes(Action<Stream> escribir)
    {
        using var destino = new MemoryStream();
        escribir(destino);
        return destino.ToArray();
    }

    private static byte[] Respuesta(string lectura) => Bytes(destino =>
    {
        switch (lectura)
        {
            case "texto": ProtocoloLecturaPdf.EscribirTexto(destino, Result.Exito(Textos)); break;
            case "palabras": ProtocoloLecturaPdf.EscribirPalabras(destino, Result.Exito(Palabras)); break;
            case "firmas": ProtocoloLecturaPdf.EscribirFirmas(destino, Result.Exito(Firmas)); break;
            default:
                ProtocoloLecturaPdf.EscribirClasificacion(destino,
                    Result.Exito(new ClasificacionDocumentoDto(TipoContenidoDocumento.Mixto, 3, [true, false, true])));
                break;
        }
    });

    private static bool SeAcepta(string lectura, byte[] respuesta) => lectura switch
    {
        "texto" => ProtocoloLecturaPdf.LeerTexto(respuesta) is not null,
        "palabras" => ProtocoloLecturaPdf.LeerPalabras(respuesta) is not null,
        "firmas" => ProtocoloLecturaPdf.LeerFirmas(respuesta, LongitudPdf) is not null,
        _ => ProtocoloLecturaPdf.LeerClasificacion(respuesta) is not null,
    };

    [Fact]
    public void Llega_lo_mismo_que_salio()
    {
        ProtocoloLecturaPdf.LeerTexto(Respuesta("texto"))!.Valor.Should().Equal(Textos);
        ProtocoloLecturaPdf.LeerPalabras(Respuesta("palabras"))!.Valor.Should().BeEquivalentTo(Palabras, o => o.WithStrictOrdering());
        ProtocoloLecturaPdf.LeerFirmas(Respuesta("firmas"), LongitudPdf)!.Valor.Should().BeEquivalentTo(Firmas, o => o.WithStrictOrdering());
        var clasificacion = ProtocoloLecturaPdf.LeerClasificacion(Respuesta("clasificacion"))!.Valor;
        clasificacion.Tipo.Should().Be(TipoContenidoDocumento.Mixto);
        clasificacion.TotalPaginas.Should().Be(3);
        clasificacion.PaginasConTextoDigital.Should().Equal(true, false, true);
    }

    [Theory]
    [InlineData("texto")]
    [InlineData("palabras")]
    [InlineData("firmas")]
    [InlineData("clasificacion")]
    public void Cortada_en_cualquier_punto_o_con_algo_detras_no_se_acepta(string lectura)
    {
        var entera = Respuesta(lectura);

        SeAcepta(lectura, entera).Should().BeTrue();
        for (var i = 0; i < entera.Length; i++)
            SeAcepta(lectura, entera[..i]).Should().BeFalse("solo llegaron {0} de {1} bytes", i, entera.Length);
        SeAcepta(lectura, [.. entera, 0]).Should().BeFalse();
        SeAcepta(lectura, [2, .. entera[1..]]).Should().BeFalse("no hay un tercer estado");
    }

    [Theory]
    [InlineData("texto", int.MaxValue)]
    [InlineData("texto", -1)]
    [InlineData("palabras", int.MaxValue)]
    [InlineData("firmas", int.MaxValue)]
    [InlineData("firmas", -1)]
    public void Un_numero_de_elementos_fuera_de_su_tope_no_reserva_nada(string lectura, int cuantos)
    {
        var antes = GC.GetAllocatedBytesForCurrentThread();

        SeAcepta(lectura, [0, .. BitConverter.GetBytes(cuantos)]).Should().BeFalse();

        (GC.GetAllocatedBytesForCurrentThread() - antes).Should().BeLessThan(1024 * 1024);
    }

    [Fact]
    public void Un_rango_que_se_sale_del_PDF_enviado_no_se_acepta()
    {
        var respuesta = Bytes(destino => ProtocoloLecturaPdf.EscribirFirmas(destino, Result.Exito<IReadOnlyList<FirmaSituadaPdf>>(
            [new([0, 10, 20, LongitudPdf], [1], "", AlcanceFirmaPdf.DocumentoCompleto)])));

        ProtocoloLecturaPdf.LeerFirmas(respuesta, LongitudPdf).Should().BeNull();
    }

    /// <summary>De que no falte ni se repita una página depende proponer la baja de quien no aparece.</summary>
    [Theory]
    [InlineData(1, 3)]
    [InlineData(2, 1)]
    [InlineData(1, 1)]
    public void Las_paginas_de_palabras_van_seguidas(int primera, int segunda)
    {
        var respuesta = Bytes(destino => ProtocoloLecturaPdf.EscribirPalabras(destino,
            Result.Exito<IReadOnlyList<PaginaPdf>>([new(primera, [], 0, 0), new(segunda, [], 0, 0)])));

        ProtocoloLecturaPdf.LeerPalabras(respuesta).Should().BeNull();
    }

    [Fact]
    public void Un_fallo_llega_con_su_codigo_y_uno_desconocido_no_se_acepta()
    {
        var respuesta = Bytes(destino => ProtocoloLecturaPdf.EscribirTexto(destino,
            Result.Fallo<IReadOnlyList<string>>(Error.Crear("ExtractorTextoDigital.DemasiadasPaginas", "Texto que no viaja"))));

        var leida = ProtocoloLecturaPdf.LeerTexto(respuesta)!;
        leida.Error.Codigo.Should().Be("ExtractorTextoDigital.DemasiadasPaginas");
        leida.Error.Mensaje.Should().NotContain("no viaja").And.Contain("2000");
        ProtocoloLecturaPdf.LeerTexto(new byte[] { 1, 200 }).Should().BeNull();
    }
}
