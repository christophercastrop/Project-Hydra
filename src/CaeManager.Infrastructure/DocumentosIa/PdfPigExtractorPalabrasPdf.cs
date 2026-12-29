using System.Diagnostics;
using CaeManager.Application.Common;
using CaeManager.Application.Trabajadores.Extraccion;
using CaeManager.Domain.Common;
using CaeManager.Infrastructure.HerramientasPdf;
using Microsoft.Extensions.Logging;
using UglyToad.PdfPig;
using UglyToad.PdfPig.Content;
using UglyToad.PdfPig.Core;
using UglyToad.PdfPig.DocumentLayoutAnalysis.WordExtractor;
using UglyToad.PdfPig.Tokens;

namespace CaeManager.Infrastructure.DocumentosIa;

/// <summary>
/// Lee las palabras de un PDF con su caja en la página, con PdfPig (Apache-2.0), para el parser
/// local de Trabajadores (<see cref="ExtractorTrabajadoresLocalService"/>). PDFsharp, que usa el
/// resto del proyecto, no expone texto con posición.
///
/// El PDF lo ha preparado un tercero (lo subió un Tenant o llegó adjunto), así que se acota antes y
/// durante la lectura: tamaño del archivo (por defecto el mismo tope que la subida,
/// <see cref="LimitesArchivoSubido.TamanoMaximoBytes"/>; Dividir pide el suyo), páginas declaradas
/// (<see cref="LectorRecuentoPaginasPdfSinAbrir"/>) y reales (se cuentan al recorrerlas, porque
/// el recuento declarado puede mentir), palabras en total y un presupuesto de tiempo que se
/// comprueba entre páginas. El coste de decodificar una sola página no se puede acotar desde aquí:
/// PdfPig no admite cancelación a mitad de página. Por eso este motor solo se construye, fuera de
/// los tests, en el proceso aparte, con su límite de memoria y de tiempo
/// (<see cref="ExtractorPalabrasPdfEnProcesoAparte"/>). Cualquier fallo —cifrado,
/// estructura rota, fuente ilegible, tope superado— es un <c>Result</c> fallido: el compositor lo
/// trata como «no cuadra» y lee con IA. Los mensajes de excepción no se registran, porque pueden
/// reproducir contenido del documento.
/// </summary>
public sealed class PdfPigExtractorPalabrasPdf(ILogger<PdfPigExtractorPalabrasPdf> logger)
{
    public Result<IReadOnlyList<PaginaPdf>> ExtraerPalabras(byte[] contenidoPdf) =>
        ExtraerPalabras(contenidoPdf, LimitesArchivoSubido.TamanoMaximoBytes);

    public Result<IReadOnlyList<PaginaPdf>> ExtraerPalabras(byte[] contenidoPdf, long tamanoMaximoBytes)
    {
        if (contenidoPdf.Length > tamanoMaximoBytes)
            return Fallo("ExtractorPalabrasPdf.ArchivoDemasiadoGrande");

        if (LectorRecuentoPaginasPdfSinAbrir.IntentarLeerRecuentoDePaginasSinAbrir(contenidoPdf) is { } declaradas
            && declaradas > LimitesLecturaPalabrasPdf.MaximoPaginas)
        {
            logger.LogWarning(
                "PDF rechazado antes de abrir: declara {PaginasDeclaradas} páginas, por encima del máximo de {MaximoPaginas}.",
                declaradas, LimitesLecturaPalabrasPdf.MaximoPaginas);

            return Fallo("ExtractorPalabrasPdf.DemasiadasPaginas");
        }

        var reloj = Stopwatch.StartNew();

        try
        {
            using var documento = PdfDocument.Open(contenidoPdf, new ParsingOptions { SkipMissingFonts = true });

            if (documento.NumberOfPages > LimitesLecturaPalabrasPdf.MaximoPaginas)
                return Fallo("ExtractorPalabrasPdf.DemasiadasPaginas");

            if (PaginasDeclaradas(documento) > documento.NumberOfPages)
                return PaginasIncompletas();

            var paginas = new List<PaginaPdf>(documento.NumberOfPages);
            long palabrasEnTotal = 0;
            var comprobados = new HashSet<IndirectReference>();

            foreach (var pagina in documento.GetPages())
            {
                if (paginas.Count >= LimitesLecturaPalabrasPdf.MaximoPaginas || reloj.Elapsed > LimitesLecturaPalabrasPdf.TiempoMaximo)
                    return Fallo("ExtractorPalabrasPdf.LimiteSuperado");

                // Una página cuyo objeto no está en el archivo llega vacía, como si estuviera en blanco.
                if (pagina.Dictionary.Data.Count == 0 || !TieneContenidoEntero(documento, pagina.Dictionary, comprobados))
                    return PaginasIncompletas();

                var todas = pagina.GetWords(NearestNeighbourWordExtractor.Instance).ToList();

                // Texto en diagonal o vertical (marcas de agua, sellos) no forma parte de ninguna tabla,
                // pero se cuenta: una página girada entera no puede pasar por una página casi vacía.
                var horizontales = todas
                    .Where(w => w.TextOrientation == TextOrientation.Horizontal)
                    .Select(w => new PalabraPdf(w.Text, w.BoundingBox.Left, w.BoundingBox.Right, w.BoundingBox.Bottom, w.BoundingBox.Top))
                    .ToList();

                palabrasEnTotal += todas.Count;
                if (palabrasEnTotal > LimitesLecturaPalabrasPdf.MaximoPalabrasEnTotal)
                    return Fallo("ExtractorPalabrasPdf.LimiteSuperado");

                paginas.Add(new PaginaPdf(pagina.Number, horizontales, ProporcionDeImagenMayor(pagina), todas.Count - horizontales.Count));
            }

            // Un PDF truncado puede entregar menos páginas de las que declara: lo que falta es texto que no se ha visto.
            if (paginas.Count != documento.NumberOfPages)
                return PaginasIncompletas();

            // Lo último: con una página ausente del árbol, este recorrido lanza y ocultaría que lo que pasa es que falta.
            if (!NodosIntermedios(documento).All(nodo => TieneContenidoEntero(documento, nodo, comprobados)))
                return PaginasIncompletas();

            return Result.Exito<IReadOnlyList<PaginaPdf>>(paginas);
        }
        catch (Exception ex) when (ex is not (OperationCanceledException or OutOfMemoryException))
        {
            logger.LogWarning("PdfPig no pudo leer el PDF ({TipoExcepcion}, {Bytes} bytes).", ex.GetType().Name, contenidoPdf.Length);
            return Fallo("ExtractorPalabrasPdf.ArchivoInvalido");
        }
    }

    private static double ProporcionDeImagenMayor(Page pagina)
    {
        var areaDePagina = pagina.Width * pagina.Height;
        if (areaDePagina <= 0)
            return 0;

        var mayor = 0d;
        foreach (var imagen in pagina.GetImages())
            mayor = Math.Max(mayor, Math.Abs(imagen.BoundingBox.Width * imagen.BoundingBox.Height));

        return Math.Min(1d, mayor / areaDePagina);
    }

    /// <summary>Como <see cref="PaginasDeclaradasPdf"/>: PdfPig también entrega las páginas que encuentra sin avisar de que faltan.</summary>
    private static int PaginasDeclaradas(PdfDocument documento) =>
        documento.Structure.Catalog.CatalogDictionary.TryGet(NameToken.Pages, out var raiz)
        && Resolver(documento, raiz) is DictionaryToken paginas
        && paginas.TryGet(NameToken.Count, out var cuenta)
        && Resolver(documento, cuenta) is NumericToken numero
            ? (int)Math.Clamp(numero.Data, 0, int.MaxValue)
            : 0;

    /// <summary>
    /// Los nodos del árbol de páginas que no son páginas: las que cuelgan de ellos heredan sus recursos. Se baja desde el catálogo,
    /// como PdfPig, y no se sube por <c>/Parent</c>, que puede faltar o apuntar a otro sitio.
    /// </summary>
    private static IEnumerable<DictionaryToken> NodosIntermedios(PdfDocument documento)
    {
        var vistos = new HashSet<IndirectReference>();
        var porBajar = new Stack<IToken>();
        if (documento.Structure.Catalog.CatalogDictionary.TryGet(NameToken.Pages, out var raiz))
            porBajar.Push(raiz);

        while (porBajar.TryPop(out var siguiente))
        {
            if ((siguiente is IndirectReferenceToken referencia && !vistos.Add(referencia.Data))
                || Resolver(documento, siguiente) is not DictionaryToken nodo
                || !nodo.TryGet(NameToken.Kids, out var hijos) || Resolver(documento, hijos) is not ArrayToken lista)
                continue;

            // Sin hijos ninguna página puede heredar estos recursos. /Count puede mentir, mandan los hijos reales.
            if (lista.Data.Count == 0)
                continue;

            yield return nodo;
            foreach (var hijo in lista.Data)
                porBajar.Push(hijo);
        }
    }

    /// <summary>
    /// Como <see cref="FlateCompleto.TieneContenidoEntero"/>, y además en los formularios de los recursos de la página o del nodo del
    /// que los hereda (<see cref="NodosIntermedios"/>), donde PdfPig también lee texto. Se miran todos, sin saber cuáles llega a dibujar.
    /// </summary>
    /// <param name="comprobados">Los de todo el documento: una cabecera común no se vuelve a descomprimir en cada página.</param>
    private static bool TieneContenidoEntero(PdfDocument documento, DictionaryToken nodo, HashSet<IndirectReference> comprobados)
    {
        var porMirar = new Stack<IToken>();
        if (nodo.TryGet(NameToken.Contents, out var contenido))
            Apilar(contenido);
        ApilarFormularios(nodo);

        while (porMirar.TryPop(out var siguiente))
        {
            // Si no se puede leer, lanza y el archivo queda sin leer: PdfPig se saltaría un formulario así, con su texto.
            switch (Resolver(documento, siguiente))
            {
                case ArrayToken partes:
                    foreach (var parte in partes.Data)
                        Apilar(parte);
                    break;
                case StreamToken flujo:
                    var subtipo = Valor(flujo.StreamDictionary, NameToken.Subtype) as NameToken;
                    if (subtipo is not null && subtipo.Data != "Form")
                        break;
                    if (!FlateCompleto.EstaEntero(flujo.Data.ToArray(), Filtros(flujo.StreamDictionary)))
                        return false;
                    ApilarFormularios(flujo.StreamDictionary);
                    break;
            }
        }

        return true;

        // Al apilar y no al sacar, y también los diccionarios: miles de formularios con los mismos recursos los apilarían miles de veces.
        bool EsNuevo(IToken valor) => valor is not IndirectReferenceToken referencia || comprobados.Add(referencia.Data);

        void Apilar(IToken valor)
        {
            if (EsNuevo(valor))
                porMirar.Push(valor);
        }

        void ApilarFormularios(DictionaryToken de)
        {
            if (de.TryGet(NameToken.Resources, out var recursos) && EsNuevo(recursos)
                && Resolver(documento, recursos) is DictionaryToken conObjetos
                && conObjetos.TryGet(NameToken.Xobject, out var objetos) && EsNuevo(objetos)
                && Resolver(documento, objetos) is DictionaryToken formularios)
                foreach (var formulario in formularios.Data.Values)
                    Apilar(formulario);
        }

        IReadOnlyList<string> Filtros(DictionaryToken de) => Valor(de, NameToken.Filter) switch
        {
            NameToken uno => ["/" + uno.Data],
            ArrayToken varios => [.. varios.Data.Select(v => Resolver(documento, v)).OfType<NameToken>().Select(n => "/" + n.Data)],
            _ => [],
        };

        IToken? Valor(DictionaryToken de, NameToken clave) => de.TryGet(clave, out var valor) ? Resolver(documento, valor) : null;
    }

    // Una referencia puede llevar a otra, y PdfPig las sigue. Tantas seguidas solo las hay en un archivo que da vueltas.
    private static IToken? Resolver(PdfDocument documento, IToken valor)
    {
        IToken? actual = valor;
        for (var saltos = 0; actual is IndirectReferenceToken referencia; saltos++)
        {
            if (saltos == 16)
                throw new InvalidDataException("Las referencias del PDF no llegan a ningún objeto.");
            actual = documento.Structure.GetObject(referencia.Data)?.Data;
        }

        return actual;
    }

    private static Result<IReadOnlyList<PaginaPdf>> PaginasIncompletas() =>
        Result.Fallo<IReadOnlyList<PaginaPdf>>(ErroresLecturaPdf.DePaginasIncompletas());

    private static Result<IReadOnlyList<PaginaPdf>> Fallo(string codigo) =>
        Result.Fallo<IReadOnlyList<PaginaPdf>>(Error.Crear(codigo, "No pudimos leer el texto de este archivo."));
}
