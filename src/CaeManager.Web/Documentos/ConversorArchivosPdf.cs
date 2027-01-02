using CaeManager.Application.Common;
using CaeManager.Application.HerramientasPdf;
using PdfSharp.Drawing;
using PdfSharp.Pdf;

namespace CaeManager.Web.Documentos;

/// <summary>
/// Convierte imágenes JPG/PNG y documentos Word (.docx) a PDF, y combina
/// varios archivos (PDF, imágenes y/o Word, en cualquier orden) en un único
/// PDF multipágina — para el caso común de subir varias fotos de las
/// páginas de un mismo documento. Imágenes usan PdfSharp directamente igual
/// que GeneradorPdfReporteDocumentos (ver esa clase sobre por qué no se usa
/// QuestPDF); Word delega en <see cref="IConversorWordPdfService"/>
/// (LibreOffice headless en Infrastructure) porque no existe una librería
/// .NET pura capaz de renderizar el layout real de un .docx.
/// </summary>
public static class ConversorArchivosPdf
{
    private const double MargenPuntos = 20;

    private static readonly string[] ExtensionesImagen = [".jpg", ".jpeg", ".png"];

    public static bool EsImagen(string nombreArchivo) =>
        ExtensionesImagen.Any(ext => nombreArchivo.EndsWith(ext, StringComparison.OrdinalIgnoreCase));

    public static bool EsPdf(string nombreArchivo) =>
        nombreArchivo.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase);

    public static bool EsWord(string nombreArchivo) =>
        nombreArchivo.EndsWith(".docx", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Memoria que costará decodificar las imágenes de <paramref name="archivos"/> al unificarlas, según las dimensiones
    /// que declaran (<see cref="DimensionesImagen.CosteDecodificacionBytes"/>) y no según su tamaño comprimido. Se
    /// decodifican de una en una y cada bitmap se suelta antes de abrir el siguiente, así que cuenta la más cara, no la
    /// suma. Cero si no hay imágenes.
    /// </summary>
    public static long CosteDecodificacionImagenesBytes(IReadOnlyList<(byte[] Contenido, string NombreArchivo)> archivos)
    {
        long maximo = 0;
        foreach (var (contenido, nombreArchivo) in archivos)
        {
            if (EsImagen(nombreArchivo))
                maximo = Math.Max(maximo, DimensionesImagen.CosteDecodificacionBytes(contenido));
        }

        return maximo;
    }

    /// <summary>
    /// Reserva, antes de <see cref="UnificarAsync"/>, la memoria que cuesta decodificar sus imágenes (OWASP API4:2023,
    /// ASVS 4.0.3 V12.1.1 y V5.2.1): <paramref name="reservaLectura"/> se calculó con el tamaño comprimido de los archivos,
    /// que no acota ese coste (un PNG de 136 KB de 12000 x 12000 px cuesta unos 789 MB). Suma el coste a lo que ya retiene
    /// la lectura <b>sin esperar</b> (<see cref="IPresupuestoMemoriaDocumentos.TryReservar"/>): esperar reteniendo la
    /// reserva de la lectura haría que varias conversiones se esperaran unas a otras hasta agotar el plazo y rechazaran
    /// trabajo que cabría por separado. Y <b>no recorta</b>: si la lectura más el coste superan el presupuesto entero, la
    /// operación no cabe nunca y se rechaza en vez de seguir con una reserva menor que su estimación. El llamador la
    /// desecha en cuanto acaba la conversión. Sin imágenes no reserva nada.
    /// </summary>
    /// <exception cref="PresupuestoMemoriaAgotadoException">
    /// No caben ahora (o no caben nunca): el llamador falla cerrado con el aviso que ya usa.
    /// </exception>
    public static ReservaMemoriaDocumentos ReservarDecodificacion(
        IPresupuestoMemoriaDocumentos presupuesto, ReservaMemoriaDocumentos reservaLectura,
        IReadOnlyList<(byte[] Contenido, string NombreArchivo)> archivos)
    {
        var coste = CosteDecodificacionImagenesBytes(archivos);
        if (coste > 0 && reservaLectura.Bytes + coste > presupuesto.Maximo)
            throw new PresupuestoMemoriaAgotadoException();

        return presupuesto.TryReservar(coste, out var reserva) ? reserva : throw new PresupuestoMemoriaAgotadoException();
    }

    /// <summary>
    /// Word conserva su cola y su plazo por archivo. Las imágenes se decodifican de una en una. Un único PDF cuya
    /// firma digital se puede conservar (<see cref="FirmaEnArchivoSubido.ConFirmaQueSeConserva"/>) pasa las mismas comprobaciones
    /// y se devuelve con los bytes que llegaron. En los demás casos el PDF es uno nuevo, sin las firmas digitales de los
    /// originales: el llamador lee <see cref="PdfCombinado.Firmas"/> y avisa antes de guardar el resultado.
    /// </summary>
    public static async Task<PdfCombinado> UnificarAsync(
        IReadOnlyList<(byte[] Contenido, string NombreArchivo)> archivos,
        IConversorWordPdfService conversorWord, ICombinadorPdfSubida combinador,
        ReservaMemoriaDocumentos? reservaLectura = null, ReservaMemoriaDocumentos? decodificacion = null,
        Action<int?>? alCambiarOrigen = null,
        bool exigirPaginas = false, CancellationToken cancellationToken = default)
    {
        if (archivos.Count is < 1 or > LimitesUnionPdf.MaximoFicheros)
            throw new InvalidDataException("La cantidad de archivos no es válida.");

        var convertidos = new byte[archivos.Count][];
        var reservaInicial = reservaLectura?.Bytes ?? 0;
        long bytesEntrada = 0;

        Task<byte[]> ObtenerPdfAsync(int indice, CancellationToken plazo)
        {
            plazo.ThrowIfCancellationRequested();
            var (contenido, nombreArchivo) = archivos[indice];
            return Task.FromResult(convertidos[indice] ?? (EsImagen(nombreArchivo) ? ConvertirImagenAPdf(contenido) : contenido));
        }

        try
        {
            // LibreOffice puede seguir cerrándose tras cancelar. No hay turno, hijo ni plazo de PDF todavía.
            for (var i = 0; i < archivos.Count; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var (contenido, nombreArchivo) = archivos[i];
                if (EsWord(nombreArchivo))
                {
                    try
                    {
                        contenido = await conversorWord.ConvertirAPdfAsync(contenido, cancellationToken);
                    }
                    catch
                    {
                        alCambiarOrigen?.Invoke(i);
                        throw;
                    }

                    // Los originales siguen vivos. Reservar cada PDF antes de retenerlo y convertir el siguiente.
                    if (reservaLectura is not null && !reservaLectura.TryAmpliarA(reservaLectura.Bytes + contenido.Length))
                        throw new PresupuestoMemoriaAgotadoException();
                    convertidos[i] = contenido;
                }

                bytesEntrada += contenido.Length;
            }

            cancellationToken.ThrowIfCancellationRequested();
            var combinado = await combinador.CombinarAsync(archivos.Count, bytesEntrada, ObtenerPdfAsync, exigirPaginas,
                alCambiarOrigen, cancellationToken);

            // Un Word o una imagen llegan aquí convertidos por la aplicación: su PDF no lleva firma de nadie.
            FirmaEnArchivoSubido[] firmas = [.. combinado.Firmas.Select((firma, i) =>
                EsWord(archivos[i].NombreArchivo) || EsImagen(archivos[i].NombreArchivo) ? FirmaEnArchivoSubido.SinFirma : firma)];
            return new PdfCombinado(
                firmas is [FirmaEnArchivoSubido.ConFirmaQueSeConserva] ? archivos[0].Contenido : combinado.Contenido, firmas);
        }
        catch (EntradaPdfRetenidaException retenida)
        {
            // La escritura pendiente puede conservar la lista completa de originales.
            retenida.RetenerHastaQueTermine(reservaLectura?.Transferir());
            retenida.RetenerHastaQueTermine(decodificacion?.Transferir());
            throw new PresupuestoMemoriaAgotadoException();
        }
        finally
        {
            reservaLectura?.ReducirA(reservaInicial);
        }
    }

    /// <summary>Página A4 con la imagen centrada y ajustada al área imprimible, sin recortarla ni deformarla.</summary>
    private static byte[] ConvertirImagenAPdf(byte[] imagen)
    {
        // ANTES de decodificar: el coste de abrir una imagen lo fijan sus
        // dimensiones, no su tamaño en disco. Medido aquí, un PNG de 136 KB de
        // 12000 x 12000 hacía reservar 789 MB — factor 5800 — y pasaba sin que
        // nada lo mirase. El tope de 10 MB de la subida no acota esto, y el
        // presupuesto del lote tampoco: cuenta bytes de fichero, y el daño
        // está en los píxeles declarados.
        if (!DimensionesImagen.EstaDentroDelLimite(imagen, out var orientacion))
            throw new InvalidDataException(
                "La imagen declara más píxeles de los admitidos y no se puede procesar.");

        using var documento = new PdfDocument();
        var pagina = documento.AddPage();
        using var graficos = XGraphics.FromPdfPage(pagina);
        using var flujoImagen = new MemoryStream(imagen);
        using var xImagen = XImage.FromStream(flujoImagen);

        var anchoDisponible = pagina.Width.Point - 2 * MargenPuntos;
        var altoDisponible = pagina.Height.Point - 2 * MargenPuntos;
        var anchoImagen = xImagen.PixelWidth * 72.0 / xImagen.HorizontalResolution;
        var altoImagen = xImagen.PixelHeight * 72.0 / xImagen.VerticalResolution;

        var intercambiaEjes = orientacion >= 5;
        var anchoOrientado = intercambiaEjes ? altoImagen : anchoImagen;
        var altoOrientado = intercambiaEjes ? anchoImagen : altoImagen;
        var factor = Math.Min(1.0, Math.Min(anchoDisponible / anchoOrientado, altoDisponible / altoOrientado));
        var anchoFinal = anchoImagen * factor;
        var altoFinal = altoImagen * factor;
        var x = pagina.Width.Point / 2;
        var y = pagina.Height.Point / 2;

        // En coordenadas de página, con Y hacia abajo. Girar o reflejar alrededor del
        // centro mantiene los márgenes sin descomprimir y recodificar el JPEG.
        graficos.MultiplyTransform(orientacion switch
        {
            2 => new XMatrix(-1, 0, 0, 1, x, y),
            3 => new XMatrix(-1, 0, 0, -1, x, y),
            4 => new XMatrix(1, 0, 0, -1, x, y),
            5 => new XMatrix(0, 1, 1, 0, x, y),
            6 => new XMatrix(0, 1, -1, 0, x, y),
            7 => new XMatrix(0, -1, -1, 0, x, y),
            8 => new XMatrix(0, -1, 1, 0, x, y),
            _ => new XMatrix(1, 0, 0, 1, x, y),
        });
        graficos.DrawImage(xImagen, -anchoFinal / 2, -altoFinal / 2, anchoFinal, altoFinal);

        using var salida = new MemoryStream();
        documento.Save(salida);
        return salida.ToArray();
    }
}
