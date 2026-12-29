using System.IO.Compression;
using PdfSharp.Pdf;
using PdfSharp.Pdf.Advanced;
using PdfSharp.Pdf.Filters;

namespace CaeManager.Infrastructure.HerramientasPdf;

/// <summary>
/// Si unos datos comprimidos con Flate llegan enteros hasta su final. A un archivo cortado le puede faltar la mitad de una hoja, y
/// uno dañado puede descomprimirse en otro texto; PDFsharp y PdfPig pueden entregar lo que salga sin avisar.
/// </summary>
internal static class FlateCompleto
{
    /// <summary>
    /// Cómo acaba lo que se vació con Z_SYNC_FLUSH: no hay bloque final ni suma. Un corte justo en un vaciado intermedio acaba
    /// igual y no se distingue.
    /// </summary>
    private static ReadOnlySpan<byte> FinDeVaciado => [0x00, 0x00, 0xFF, 0xFF];

    private static ReadOnlySpan<byte> SumaDeNada => [0x00, 0x00, 0x00, 0x01];

    /// <summary>
    /// Verdadero también si los datos no llevan cabecera de Flate y no se dejan descomprimir: de eso se queja quien los lee. La
    /// suma de comprobación del final no se exige, porque hay generadores que la omiten; si está, tiene que cuadrar.
    /// </summary>
    public static bool Es(ReadOnlySpan<byte> datos)
    {
        var cabecera = datos.Length >= 2 && (datos[0] & 0x0F) == 8 && (datos[0] * 256 + datos[1]) % 31 == 0 ? 2 : 0;
        // Una hoja en blanco: sin un solo byte, o con la cabecera y la suma de no haber escrito nada, que es como la deja PdfPig.
        if (datos.IsEmpty || (cabecera > 0 && datos[cabecera..].SequenceEqual(SumaDeNada)))
            return true;

        // Sin suma no se ve cualquier daño, pero sí el que no se deja descomprimir.
        var sinSaltos = datos.TrimEnd("\r\n"u8);
        if (sinSaltos.EndsWith(FinDeVaciado))
            return cabecera == 0 || !Descomprimir(sinSaltos[cabecera..], origen => new DeflateStream(origen, CompressionMode.Decompress)).Danado;

        // Con cabecera se comprueba también la suma: un byte cambiado se descomprime sin error y deja otro texto. Si la suma no
        // está, solo se pide el bloque final.
        if (cabecera > 0)
        {
            var (falta, danado) = Descomprimir(datos, origen => new ZLibStream(origen, CompressionMode.Decompress));
            if (danado || !falta)
                return !danado;
        }

        return !Descomprimir(datos[cabecera..], origen => new DeflateStream(origen, CompressionMode.Decompress)).Falta;
    }

    private static (bool Falta, bool Danado) Descomprimir(ReadOnlySpan<byte> datos, Func<Stream, Stream> abrir)
    {
        using var origen = new OrigenQueSabeSiFaltan(datos.ToArray());
        using var descompresor = abrir(origen);
        var bloque = new byte[81_920];
        try
        {
            while (descompresor.Read(bloque) > 0)
            {
            }

            return (origen.Faltan, false);
        }
        catch (InvalidDataException)
        {
            // Dañado, o cortado: lo segundo lo dice el origen.
            return (origen.Faltan, !origen.Faltan);
        }
    }

    /// <summary>Si a ninguna de las partes del contenido de la página le falta el final. Las que no van en Flate no se miran.</summary>
    public static bool TieneContenidoEntero(PdfPage pagina)
    {
        // Por Elements y no por pagina.Contents, que al tocarla deja los flujos ya descomprimidos y sin rastro del corte.
        var contenido = Resolver(pagina.Elements["/Contents"]);
        IEnumerable<PdfItem?> partes = contenido is PdfArray varias ? varias.Elements.Select(Resolver) : [contenido];
        return partes.OfType<PdfDictionary>().All(parte => parte.Stream is not { } flujo || EstaEntero(flujo.Value, Nombres(parte.Elements["/Filter"])));
    }

    /// <param name="filtros">En el orden en que se deshacen, con su barra. Solo se mira el primero que sea Flate, no otro que lleve dentro.</param>
    public static bool EstaEntero(byte[] datos, IReadOnlyList<string> filtros)
    {
        foreach (var filtro in filtros)
        {
            if (filtro is "/FlateDecode" or "/Fl")
                return Es(datos);
            if (filtro is not ("/ASCII85Decode" or "/A85" or "/ASCIIHexDecode" or "/AHx" or "/LZWDecode" or "/LZW"))
                return true;
            if (Filtering.Decode(datos, filtro, null!) is not { } sinFiltro)
                return true;
            datos = sinFiltro;
        }

        return true;
    }

    private static PdfItem? Resolver(PdfItem? item) => item is PdfReference referencia ? referencia.Value : item;

    private static List<string> Nombres(PdfItem? filtro) => Resolver(filtro) switch
    {
        PdfName nombre => [nombre.Value],
        PdfArray varios => [.. varios.Elements.Select(Resolver).OfType<PdfName>().Select(n => n.Value)],
        _ => [],
    };

    /// <summary>El descompresor solo pide más después del último byte si no ha visto el bloque final.</summary>
    private sealed class OrigenQueSabeSiFaltan(byte[] datos) : MemoryStream(datos, writable: false)
    {
        public bool Faltan { get; private set; }

        public override int Read(Span<byte> buffer) => Anotar(base.Read(buffer), buffer.Length);

        public override int Read(byte[] buffer, int offset, int count) => Anotar(base.Read(buffer, offset, count), count);

        private int Anotar(int leidos, int pedidos)
        {
            Faltan |= leidos == 0 && pedidos > 0;
            return leidos;
        }
    }
}
