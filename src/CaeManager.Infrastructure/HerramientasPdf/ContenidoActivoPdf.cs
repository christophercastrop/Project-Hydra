using PdfSharp.Pdf;
using PdfSharp.Pdf.Advanced;

namespace CaeManager.Infrastructure.HerramientasPdf;

/// <summary>
/// Si un PDF puede llevar algo más que páginas que se miran: código, acciones que abren un programa, un archivo o un envío,
/// archivos adjuntos, multimedia o formularios XFA. Los enlaces a otra página y a una dirección web o de correo se admiten.
///
/// <para>
/// Mira dos veces. Primero los objetos que PDFsharp ha cargado, con las claves y los nombres ya decodificados. Después, sin
/// PDFsharp, los nombres escritos en todo el archivo y en sus flujos de objetos comprimidos: así cuentan también los objetos a
/// los que no apunta la tabla de referencias (revisiones anteriores, objetos sueltos), que otro lector sí podría usar.
/// </para>
///
/// <para>
/// Falla en cerrado: lo que no se puede medir o leer cuenta como contenido activo. Un falso positivo solo hace que el archivo se
/// reescriba con aviso. No es un antivirus: no mira el contenido de imágenes ni de fuentes.
/// </para>
/// </summary>
internal static class ContenidoActivoPdf
{
    /// <summary>Claves que solo existen para llevar código, acciones automáticas, archivos o multimedia.</summary>
    private static readonly HashSet<string> Claves = new(StringComparer.Ordinal)
    {
        "/JS", "/JavaScript", "/AA", "/EmbeddedFiles", "/EF", "/UF", "/AF", "/XFA", "/Collection", "/Renditions", "/Launch",
        "/RichMediaContent", "/RichMediaSettings", "/Movie", "/Sound", "/FFilter", "/FDecodeParms",
    };

    /// <summary>Valores de <c>/S</c>, <c>/Type</c> o <c>/Subtype</c> con el mismo significado.</summary>
    private static readonly HashSet<string> Nombres = new(StringComparer.Ordinal)
    {
        "/JavaScript", "/Launch", "/SubmitForm", "/ImportData", "/GoToR", "/GoToE", "/GoTo3DView", "/Rendition", "/Movie",
        "/Sound", "/RichMedia", "/RichMediaExecute", "/3D", "/Screen", "/FileAttachment", "/EmbeddedFile", "/Filespec", "/PS",
    };

    private static readonly HashSet<string> Todos = [.. Claves, .. Nombres];

    /// <summary>Fuera de un flujo de objetos hay datos binarios: un nombre corto saldría por azar en un archivo grande.</summary>
    private const int LongitudMinimaEnBinario = 6;

    private static readonly int LongitudMaxima = Todos.Max(nombre => nombre.Length);

    private static readonly string[] EsquemasDeEnlace = ["http://", "https://", "mailto:", "tel:"];

    public static bool PuedeLlevar(byte[] pdf, IEnumerable<PdfDictionary> diccionarios)
    {
        if (diccionarios.Any(EsActivo) || NombraAlguno(pdf, LongitudMinimaEnBinario))
            return true;

        var enFlujos = false;
        var medido = AcotadorEstructuraPdf.Medir(pdf, alLeerFlujoDeObjetos: contenido => enFlujos |= NombraAlguno(contenido, 0));
        return medido is null || enFlujos;
    }

    private static bool EsActivo(PdfDictionary diccionario)
    {
        var elementos = diccionario.Elements;
        if (elementos.Keys.Any(Claves.Contains))
            return true;

        foreach (var clave in (string[])["/S", "/Type", "/Subtype"])
            if (Nombre(elementos[clave]) is { } nombre && Nombres.Contains(nombre))
                return true;

        // En una anotación /F es un número; como texto es el nombre de un archivo externo.
        if (Texto(elementos["/F"]) is not null)
            return true;

        if (Texto(elementos["/URI"]) is { } direccion && !EsEnlaceAdmitido(direccion))
            return true;

        return ((string[])["/A", "/PA", "/OpenAction", "/Next"]).Any(clave => EsAccionNoAdmitida(elementos[clave]));
    }

    /// <summary>
    /// Una acción es un diccionario con <c>/S</c>, o una lista de ellas en <c>/Next</c>. Sin <c>/S</c> es otra cosa (un destino,
    /// el siguiente marcador, los atributos de un elemento de estructura).
    /// </summary>
    private static bool EsAccionNoAdmitida(PdfItem? valor) => Resolver(valor) switch
    {
        PdfDictionary accion => accion.Elements.ContainsKey("/S") && Nombre(accion.Elements["/S"]) is not ("/GoTo" or "/URI"),
        PdfArray lista => lista.Elements.Any(elemento =>
            Resolver(elemento) is PdfDictionary accion && EsAccionNoAdmitida(accion)),
        _ => false,
    };

    /// <summary>Sin esquema es una dirección escrita a medias («www.ejemplo.es»); una ruta de red o de disco lleva «\», «:» o empieza por «/».</summary>
    private static bool EsEnlaceAdmitido(string direccion) =>
        EsquemasDeEnlace.Any(esquema => direccion.StartsWith(esquema, StringComparison.OrdinalIgnoreCase))
        || (direccion.IndexOfAny([':', '\\']) < 0 && !direccion.StartsWith('/'));

    /// <summary>Si aparece alguno de los nombres, también escrito con caracteres codificados (<c>/Java#53cript</c>).</summary>
    private static bool NombraAlguno(ReadOnlySpan<byte> contenido, int longitudMinima)
    {
        Span<char> nombre = stackalloc char[LongitudMaxima + 1];
        for (var desde = 0; desde < contenido.Length;)
        {
            var relativo = contenido[desde..].IndexOf((byte)'/');
            if (relativo < 0)
                return false;

            var posicion = desde + relativo + 1;
            desde = posicion;
            nombre[0] = '/';
            var longitud = 1;
            while (posicion < contenido.Length && longitud < nombre.Length && !TerminaNombre(contenido[posicion]))
            {
                if (contenido[posicion] == '#' && posicion + 2 < contenido.Length
                    && char.IsAsciiHexDigit((char)contenido[posicion + 1]) && char.IsAsciiHexDigit((char)contenido[posicion + 2]))
                {
                    nombre[longitud++] = (char)(Convert.FromHexString(
                        [(char)contenido[posicion + 1], (char)contenido[posicion + 2]])[0]);
                    posicion += 3;
                }
                else
                {
                    nombre[longitud++] = (char)contenido[posicion++];
                }
            }

            if (longitud >= longitudMinima && longitud <= LongitudMaxima
                && Todos.GetAlternateLookup<ReadOnlySpan<char>>().Contains(nombre[..longitud]))
                return true;
        }

        return false;
    }

    private static bool TerminaNombre(byte valor) =>
        valor is 0 or 9 or 10 or 12 or 13 or 32 or (byte)'(' or (byte)')' or (byte)'<' or (byte)'>' or (byte)'[' or (byte)']'
            or (byte)'{' or (byte)'}' or (byte)'/' or (byte)'%';

    private static PdfItem? Resolver(PdfItem? elemento) => elemento is PdfReference referencia ? referencia.Value : elemento;

    private static string? Nombre(PdfItem? elemento) => Resolver(elemento) switch
    {
        PdfName nombre => nombre.Value,
        PdfNameObject nombre => nombre.Value,
        _ => null,
    };

    private static string? Texto(PdfItem? elemento) => Resolver(elemento) switch
    {
        PdfString texto => texto.Value,
        PdfStringObject texto => texto.Value,
        _ => null,
    };
}
