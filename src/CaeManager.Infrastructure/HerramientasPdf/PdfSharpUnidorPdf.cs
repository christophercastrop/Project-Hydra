using CaeManager.Application.Common;
using CaeManager.Application.HerramientasPdf;
using CaeManager.Domain.Common;
using Microsoft.Extensions.Logging;
using PdfSharp.Pdf;
using PdfSharp.Pdf.Advanced;
using PdfSharp.Pdf.IO;

namespace CaeManager.Infrastructure.HerramientasPdf;

/// <summary>
/// El motor que une PDF con PDFsharp. No es <see cref="IUnidorPdf"/> a propósito: solo corre dentro del proceso aparte
/// (<see cref="ProcesoHerramientasPdf"/>), con su límite duro de memoria y de tiempo, porque PDFsharp carga todos los objetos
/// al abrir y no deja acotar ni interrumpir ese trabajo. El proceso web llega aquí a través de
/// <see cref="UnidorPdfEnProcesoAparte"/>.
///
/// Los PDF los sube un tercero, así que se acotan antes de abrirlos: por tamaño, por páginas declaradas y por el coste de su
/// estructura (<see cref="AcotadorEstructuraPdf"/>: objetos declarados y lo que se descomprime de flujos de objetos y tablas
/// comprimidas). El acotador es una primera barrera barata, no la garantía: la revisión encontró formas de pasarlo, y lo que
/// lo pase agota el proceso aparte, no la aplicación. Después, por las páginas reales y por el total del unido. Los mensajes
/// de excepción no se registran porque pueden reproducir contenido del documento.
///
/// Un PDF unido es un documento nuevo: copia las páginas y no conserva la firma electrónica de ninguno. La firma se detecta
/// por la estructura del PDF ya abierto, sin validarla: un diccionario con <c>/ByteRange</c> y <c>/Contents</c> (o
/// <c>/Type /Sig</c> o <c>/DocTimeStamp</c>), o un campo cuyo valor es uno. Ni <c>/Type</c> ni el <c>/FT</c> del propio campo
/// son obligatorios (ISO 32000-1, 12.7.3.1 y 12.8.1), así que no se exigen. PDFsharp decodifica los nombres (<c>/Byte#52ange</c>
/// es <c>/ByteRange</c>), así que un nombre codificado no esconde la firma, y un comentario con esas letras no la finge.
/// Sirve para avisar de que se pierde y para no estampar una firma en campo sobre un PDF que la lleva. No basta para guardar
/// el archivo tal como llegó: eso lo decide <see cref="ConservacionPdfFirmado"/>, que sí comprueba la firma.
/// </summary>
public sealed class PdfSharpUnidorPdf(ILogger<PdfSharpUnidorPdf> logger)
{
    // La subida admite protección solo de propietario y no aplica el límite de 500 páginas de Unir.
    // «esLaUnica»: solo entonces se puede entregar el archivo tal como llegó, y solo entonces se comprueba si procede.
    internal static byte IncorporarSubida(PdfDocument destino, byte[] pdf, bool exigirPaginas, bool esLaUnica = false,
        Func<Func<bool>, bool?>? enPlazo = null, PresupuestoLecturaPdf? presupuesto = null)
    {
        var restantes = ProtocoloProcesoHerramientasPdf.MaximoPaginasSubida - destino.PageCount;
        if (LectorRecuentoPaginasPdfSinAbrir.IntentarLeerRecuentoDePaginasSinAbrir(pdf) is long declaradas
            && declaradas > restantes)
            return ProtocoloProcesoHerramientasPdf.ExcesoPaginas;

        using var flujo = new MemoryStream(pdf);
        using var origen = PdfReader.Open(flujo, PdfDocumentOpenMode.Import);
        if (origen.PageCount > restantes)
            return ProtocoloProcesoHerramientasPdf.ExcesoPaginas;
        if (exigirPaginas && origen.PageCount == 0)
            return ProtocoloProcesoHerramientasPdf.SinPaginas;

        // Antes de recorrerlas: PDFsharp rehace entonces el recuento con las que encuentra.
        var declaradasAlAbrir = PaginasDeclaradasPdf.Leer(origen);

        var firma = EstadoSegunFirma(origen);
        if (!esLaUnica || firma != ProtocoloProcesoHerramientasPdf.IncorporadoConFirma)
            return Incorporar(destino, origen) < declaradasAlAbrir ? ProtocoloProcesoHerramientasPdf.FaltanPaginas : firma;

        // Antes de quitar los valores de firma, que se vacían en este mismo documento.
        enPlazo ??= comprobar => ConservacionPdfFirmado.EnPlazo(comprobar, ConservacionPdfFirmado.Plazo);
        var seConserva = enPlazo(() => ConservacionPdfFirmado.SePuedeConservar(
            pdf, origen, () => [.. Diccionarios(origen)], EsDiccionarioDeFirma, presupuesto ?? new PresupuestoLecturaPdf()));
        if (seConserva is not null)
        {
            var incorporadas = Incorporar(destino, origen);
            // El archivo que se conserva se guarda tal como llegó: quien lo lea verá que le faltan.
            return seConserva.Value ? ProtocoloProcesoHerramientasPdf.IncorporadoConFirmaQueSeConserva
                : incorporadas < declaradasAlAbrir ? ProtocoloProcesoHerramientasPdf.FaltanPaginas
                : firma;
        }

        // La comprobación puede seguir leyendo ese documento: se incorpora otro abierto de los mismos bytes.
        using var otroFlujo = new MemoryStream(pdf);
        using var otro = PdfReader.Open(otroFlujo, PdfDocumentOpenMode.Import);
        return Incorporar(destino, otro) < declaradasAlAbrir ? ProtocoloProcesoHerramientasPdf.FaltanPaginas : firma;
    }

    /// <summary>Copia las páginas que encuentra y dice cuántas son.</summary>
    private static int Incorporar(PdfDocument destino, PdfDocument origen)
    {
        QuitarValoresDeFirma(origen);
        var paginas = 0;
        foreach (var pagina in origen.Pages)
        {
            destino.AddPage(pagina);
            paginas++;
        }

        return paginas;
    }

    /// <summary>
    /// La subida admite archivos con objetos de forma inesperada, así que uno que no se deja mirar no rechaza la entrada: si
    /// ningún otro objeto es una firma, no se sabe si la lleva.
    /// </summary>
    private static byte EstadoSegunFirma(PdfDocument documento)
    {
        var sinSaber = false;
        foreach (var diccionario in Diccionarios(documento))
        {
            try
            {
                if (EsFirma(diccionario))
                    return ProtocoloProcesoHerramientasPdf.IncorporadoConFirma;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                sinSaber = true;
            }
        }

        return sinSaber ? ProtocoloProcesoHerramientasPdf.IncorporadoSinSaberFirma : ProtocoloProcesoHerramientasPdf.Incorporado;
    }

    public Result<InfoPdfParaUnir> Inspeccionar(byte[] contenidoPdf) =>
        Inspeccionar(contenidoPdf, LimitesUnionPdf.MaximoPaginasTotales);

    /// <summary>La inspección previa a la firma en campo, que admite más páginas que una unión.</summary>
    public Result<InfoPdfParaUnir> InspeccionarParaFirmar(byte[] contenidoPdf) =>
        Inspeccionar(contenidoPdf, LimitesUnionPdf.MaximoPaginasFirmaEnCampo);

    private Result<InfoPdfParaUnir> Inspeccionar(byte[] contenidoPdf, int maximoPaginas)
    {
        var abierto = Abrir(contenidoPdf, maximoPaginas);
        if (!abierto.EsExitoso)
            return Result.Fallo<InfoPdfParaUnir>(abierto.Error);

        using var documento = abierto.Valor.Documento;
        try
        {
            // Recorrer los objetos de un PDF ajeno también puede lanzar (un /FT o un /V que no tienen la forma esperada):
            // es un archivo ilegible, no un fallo de la herramienta.
            return Result.Exito(new InfoPdfParaUnir(documento.PageCount, EstaFirmado(documento), abierto.Valor.BytesEstructura));
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            logger.LogInformation("No se pudo inspeccionar un PDF para unir ({Tipo}).", ex.GetType().Name);
            return Fallo<InfoPdfParaUnir>(ErroresUnirPdf.Ilegible, "No hemos podido leer este PDF.");
        }
    }

    public Result<PdfUnido> Unir(IReadOnlyList<byte[]> pdfs)
    {
        var origenes = new List<PdfDocument>(pdfs.Count);
        try
        {
            using var unido = new PdfDocument();
            var paginas = 0;

            foreach (var contenido in pdfs)
            {
                var abierto = Abrir(contenido, LimitesUnionPdf.MaximoPaginasTotales);
                if (!abierto.EsExitoso)
                    return Result.Fallo<PdfUnido>(abierto.Error);

                // Se conserva abierto hasta guardar: las páginas importadas pueden seguir leyendo de su origen.
                var origen = abierto.Valor.Documento;
                origenes.Add(origen);
                paginas += origen.PageCount;
                if (paginas > LimitesUnionPdf.MaximoPaginasTotales)
                    return Fallo<PdfUnido>(ErroresUnirPdf.DemasiadasPaginas, "El PDF unido tiene demasiadas páginas.");

                Incorporar(unido, origen);
            }

            using var salida = new MemoryStream();
            unido.Save(salida, closeStream: false);
            return Result.Exito(new PdfUnido(salida.ToArray(), paginas));
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            logger.LogInformation("No se pudo unir un PDF ({Tipo}).", ex.GetType().Name);
            return Fallo<PdfUnido>(ErroresUnirPdf.Ilegible, "No hemos podido unir estos PDF.");
        }
        finally
        {
            foreach (var origen in origenes)
                origen.Dispose();
        }
    }

    private Result<(PdfDocument Documento, long BytesEstructura)> Abrir(byte[] contenidoPdf, int maximoPaginas)
    {
        if (contenidoPdf.Length == 0)
            return Fallo<(PdfDocument, long)>(ErroresUnirPdf.Ilegible, "El PDF está vacío.");

        if (contenidoPdf.Length > LimitesUnionPdf.TamanoMaximoTotalBytes)
            return Fallo<(PdfDocument, long)>(ErroresUnirPdf.DemasiadoGrande, "El PDF supera el tamaño máximo.");

        if (LectorRecuentoPaginasPdfSinAbrir.IntentarLeerRecuentoDePaginasSinAbrir(contenidoPdf) is { } declaradas && declaradas > maximoPaginas)
            return Fallo<(PdfDocument, long)>(ErroresUnirPdf.DemasiadasPaginas, "El PDF tiene demasiadas páginas.");

        var cifrado = contenidoPdf.AsSpan().IndexOf("/Encrypt"u8) >= 0;

        // Antes de PDFsharp, que carga todos los objetos y no deja acotar ni cortar ese trabajo.
        long? estructura;
        try
        {
            estructura = AcotadorEstructuraPdf.Medir(contenidoPdf);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            logger.LogInformation("PDF no medible para unir ({Tipo}).", ex.GetType().Name);
            estructura = null;
        }

        if (estructura is not { } bytesEstructura)
        {
            // Un PDF cifrado no se deja medir (sus flujos de objetos van cifrados) y tampoco se abriría sin la contraseña.
            logger.LogInformation("PDF rechazado antes de abrir para unir: estructura fuera de los topes (cifrado: {Cifrado}).", cifrado);
            return cifrado
                ? Fallo<(PdfDocument, long)>(ErroresUnirPdf.ConContrasena, "El PDF tiene contraseña.")
                : Fallo<(PdfDocument, long)>(ErroresUnirPdf.DemasiadoComplejo, "El PDF es demasiado complejo para unirlo.");
        }

        PdfDocument documento;
        try
        {
            documento = PdfReader.Open(new MemoryStream(contenidoPdf, writable: false), PdfDocumentOpenMode.Import);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            logger.LogInformation("PDF no legible para unir ({Tipo}, cifrado: {Cifrado}).", ex.GetType().Name, cifrado);

            return cifrado
                ? Fallo<(PdfDocument, long)>(ErroresUnirPdf.ConContrasena, "El PDF tiene contraseña.")
                : Fallo<(PdfDocument, long)>(ErroresUnirPdf.Ilegible, "No hemos podido leer este PDF.");
        }

        try
        {
            // Dentro: un recuento que no es un entero también lanza.
            if (documento.PageCount > maximoPaginas)
            {
                documento.Dispose();
                return Fallo<(PdfDocument, long)>(ErroresUnirPdf.DemasiadasPaginas, "El PDF tiene demasiadas páginas.");
            }

            if (PaginasDeclaradasPdf.Faltan(documento))
            {
                documento.Dispose();
                return Fallo<(PdfDocument, long)>(ErroresUnirPdf.FaltanPaginas, "Al PDF le faltan páginas.");
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            documento.Dispose();
            logger.LogInformation("PDF sin páginas legibles para unir ({Tipo}).", ex.GetType().Name);
            return Fallo<(PdfDocument, long)>(ErroresUnirPdf.Ilegible, "No hemos podido leer este PDF.");
        }

        return Result.Exito((documento, bytesEstructura));
    }

    /// <summary>
    /// Todos los diccionarios ya cargados (acotados por <see cref="AcotadorEstructuraPdf"/>), también los escritos dentro de
    /// otro objeto: un campo de firma debería ser un objeto propio, pero un PDF ajeno puede no cumplirlo. Las referencias no se
    /// siguen, porque su objeto ya sale por su cuenta; lo directo es un árbol, así que el recorrido termina.
    /// </summary>
    private static IEnumerable<PdfDictionary> Diccionarios(PdfDocument documento)
    {
        var porVer = new Stack<PdfItem>();
        foreach (var objeto in documento.Internals.GetAllObjects())
        {
            porVer.Push(objeto);
            while (porVer.TryPop(out var elemento))
            {
                IEnumerable<PdfItem?> hijos = [];
                if (elemento is PdfDictionary diccionario)
                {
                    yield return diccionario;
                    hijos = diccionario.Elements.Values;
                }
                else if (elemento is PdfArray matriz)
                {
                    hijos = matriz.Elements;
                }

                foreach (var hijo in hijos)
                    if (hijo is PdfDictionary or PdfArray)
                        porVer.Push(hijo);
            }
        }
    }

    private static bool EstaFirmado(PdfDocument documento) => Diccionarios(documento).Any(EsFirma);

    private static bool EsFirma(PdfDictionary diccionario) =>
        EsDiccionarioDeFirma(diccionario) || ValorConRangoFirmado(diccionario) is not null;

    /// <summary>El <c>/Contents</c> de una firma es una cadena; el de una página es un flujo, y no la convierte en firma.</summary>
    private static bool EsDiccionarioDeFirma(PdfDictionary diccionario) => diccionario.Elements.ContainsKey(RangoFirmado)
        && (Resolver(diccionario.Elements["/Contents"]) is PdfString or PdfStringObject
            || diccionario.Elements.GetName("/Type") is "/Sig" or "/DocTimeStamp");

    /// <summary>
    /// Importar una página copia sus anotaciones, y con el recuadro de una firma visible viaja su valor: el PDF nuevo
    /// parecería firmado con una firma que ya no vale. El recuadro y su dibujo se conservan; se vacía cada diccionario de
    /// firma y se suelta del campo que lo usa. Lo que no se reconoce como firma no se toca.
    /// </summary>
    internal static void QuitarValoresDeFirma(PdfDocument documento)
    {
        var firmas = new List<PdfDictionary>();
        foreach (var diccionario in Diccionarios(documento).ToList())
        {
            if (ValorConRangoFirmado(diccionario) is { } valor)
            {
                firmas.Add(valor);
                diccionario.Elements.Remove("/V");
            }

            try
            {
                if (EsDiccionarioDeFirma(diccionario))
                    firmas.Add(diccionario);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                // Un /Type que no es un nombre: ya consta como «no se sabe», y no impide incorporar el archivo.
            }
        }

        foreach (var firma in firmas)
            firma.Elements.Clear();
    }

    /// <summary>El valor de un campo si es un diccionario con rango firmado. El de un campo de texto es de otro tipo, y no lanza.</summary>
    private static PdfDictionary? ValorConRangoFirmado(PdfDictionary campo) =>
        Resolver(campo.Elements["/V"]) is PdfDictionary valor && valor.Elements.ContainsKey(RangoFirmado) ? valor : null;

    private static PdfItem? Resolver(PdfItem? elemento) => elemento is PdfReference referencia ? referencia.Value : elemento;

    private const string RangoFirmado = "/ByteRange";

    private static Result<T> Fallo<T>(string codigo, string mensaje) => Result.Fallo<T>(Error.Crear(codigo, mensaje));
}
