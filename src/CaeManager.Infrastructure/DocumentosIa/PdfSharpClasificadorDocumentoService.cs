using System.Security.Cryptography;
using CaeManager.Application.Common;
using CaeManager.Domain.Common;
using CaeManager.Infrastructure.HerramientasPdf;
using Microsoft.Extensions.Logging;
using PdfSharp.Pdf;
using PdfSharp.Pdf.Content;
using PdfSharp.Pdf.Content.Objects;
using PdfSharp.Pdf.IO;

namespace CaeManager.Infrastructure.DocumentosIa;

/// <summary>
/// Clasificación local de documentos (Fase 1 de Project-Hydra-Negocio/tecnico/docs/ARQUITECTURA-IA-DOCUMENTAL.md),
/// sin ninguna llamada a IA. Reutiliza PdfSharp (ya dependencia del proyecto
/// para generar/combinar PDFs, ver ConversorArchivosPdf) en vez de añadir una
/// librería nueva de extracción de texto — su lector de contenido
/// (<see cref="ContentReader"/>) ya expone los operadores de cada página, así
/// que detectar "¿esta página tiene texto real?" es preguntar si aparece
/// algún operador de mostrar texto (Tj/TJ/'/") en su secuencia de contenido,
/// sin necesitar una API de extracción de texto dedicada.
///
/// Es el motor, no el servicio que usa la aplicación: abre el PDF en el proceso en el que se le llama y su coste no se puede
/// acotar desde dentro. Fuera de los tests solo lo construye el proceso aparte (<see cref="ClasificadorDocumentoEnProcesoAparte"/>).
/// </summary>
public class PdfSharpClasificadorDocumentoService(
    ILogger<PdfSharpClasificadorDocumentoService> logger)
{
    private static readonly HashSet<string> OperadoresDeTexto = new(StringComparer.Ordinal) { "Tj", "TJ", "'", "\"" };

    /// <summary>
    /// REC-186: este método es el primer paso de DocumentAIRouterService
    /// (ClasificarAsync se llama antes que cualquier comprobación de
    /// tamaño — MaximoPaginasEscaneadasPorDocumento actúa mucho después,
    /// sobre páginas ya clasificadas), y el contenido llega sin filtrar
    /// desde una subida de portal, un adjunto de WhatsApp o un adjunto de
    /// correo entrante (DetectarCamposDocumentoCommand,
    /// DetectarActualizacionDocumentoDesdeAdjuntoCommand, los dos
    /// IngestaWebhook*HostedService). Sin este tope, PdfReader.Open pagaba
    /// el coste de parsear el árbol de páginas completo (217-380 ms sobre
    /// 20 000 páginas, medido REC-176/REC-186 — los cuatro
    /// PdfDocumentOpenMode públicos miden igual) sobre un PDF que nadie
    /// había mirado todavía. Mismo orden de magnitud que
    /// MaximoPaginasCombinadas de ConversorArchivosPdf (REC-176): generoso
    /// para un documento real, no una cota medida contra un punto de
    /// ruptura de PdfSharp. En documentos cifrados o con xref comprimida
    /// (PDF 1.5+) LectorRecuentoPaginasPdfSinAbrir se abstiene, y el recuento
    /// se comprueba tras abrir, ya dentro de los límites del proceso aparte.
    /// </summary>
    private const int MaximoPaginasDocumento = HerramientasPdf.ProtocoloLecturaPdf.MaximoPaginas;

    public Result<ClasificacionDocumentoDto> ClasificarPdf(byte[] contenido)
    {
        // ANTES de abrir con PdfReader (que parsea el árbol de páginas
        // completo — ver el doc-comment de MaximoPaginasDocumento): para la
        // forma "clásica" de PDF esto ya sabe si el documento se pasaría de
        // tope sin pagar ese coste. Si no puede determinarlo (cifrado, xref
        // comprimida...) devuelve null y no cambia nada: el try/catch de
        // más abajo, sobre PdfReader.Open, sigue intacto como red de
        // seguridad — la decisión de aceptar o rechazar nunca cambia por
        // esta comprobación, solo CUÁNDO se paga el coste de parsear.
        if (LectorRecuentoPaginasPdfSinAbrir.IntentarLeerRecuentoDePaginasSinAbrir(contenido) is { } paginasDeclaradas &&
            paginasDeclaradas > MaximoPaginasDocumento)
        {
            logger.LogWarning(
                "Documento rechazado antes de abrir: declara {PaginasDeclaradas} páginas, por encima del máximo de {MaximoPaginas} (hash {HashContenido}).",
                paginasDeclaradas, MaximoPaginasDocumento, CalcularHash(contenido));

            return DemasiadasPaginas();
        }

        try
        {
            using var flujo = new MemoryStream(contenido);
            using var documento = PdfReader.Open(flujo, PdfDocumentOpenMode.Import);

            // Antes de recorrerlas: PDFsharp rehace entonces el árbol y su recuento con las que encuentra.
            var declaradas = PaginasDeclaradasPdf.Leer(documento);

            // El recuento de arriba se abstiene ante una xref comprimida o un PDF cifrado.
            if (documento.PageCount > MaximoPaginasDocumento)
                return DemasiadasPaginas();

            var paginas = documento.Pages.Cast<PdfPage>().ToList();
            if (declaradas > paginas.Count || !paginas.TrueForAll(FlateCompleto.TieneContenidoEntero))
                return Result.Fallo<ClasificacionDocumentoDto>(ErroresLecturaPdf.DePaginasIncompletas());

            var paginasConTexto = paginas.ConvertAll(TienePaginaTextoDigital);
            var tipo = paginasConTexto.Count == 0 ? TipoContenidoDocumento.Escaneado
                : paginasConTexto.All(tieneTexto => tieneTexto) ? TipoContenidoDocumento.Digital
                : paginasConTexto.All(tieneTexto => !tieneTexto) ? TipoContenidoDocumento.Escaneado
                : TipoContenidoDocumento.Mixto;

            return Result.Exito(new ClasificacionDocumentoDto(tipo, paginasConTexto.Count, paginasConTexto));
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // El registro conserva un diagnóstico depurado del fallo de clasificación.
            // El Result conserva el mensaje previsto para el usuario.
            //
            // No se interpola nombreArchivo: el nombre de archivo que sube un
            // tenant puede llevar dato de categoría especial (art. 9 RGPD) —
            // nombre de trabajador, DNI, tipo de aptitud médica. En su lugar
            // se registra el mismo hash SHA-256 del contenido que
            // DocumentAIRouterService ya guarda en AuditoriaExtraccionIa para
            // este mismo fallo (mismo criterio que cerró el hueco equivalente
            // en el Módulo 3, PR #383), así que el hash sigue permitiendo
            // correlacionar el registro con la fila de auditoría.
            logger.LogError(
                "No se pudo clasificar el archivo (hash {HashContenido}). {Diagnostico}",
                CalcularHash(contenido), DiagnosticoExcepcion.Describir(ex));

            return Result.Fallo<ClasificacionDocumentoDto>(Error.Crear(
                "ClasificacionDocumento.ArchivoInvalido", "No pudimos leer este archivo para clasificarlo."));
        }
    }

    private static Result<ClasificacionDocumentoDto> DemasiadasPaginas() => Result.Fallo<ClasificacionDocumentoDto>(Error.Crear(
        "ClasificacionDocumento.DemasiadasPaginas",
        $"Este archivo declara más de {MaximoPaginasDocumento} páginas y no se puede procesar."));

    private static string CalcularHash(byte[] contenido) => Convert.ToHexStringLower(SHA256.HashData(contenido));

    private static bool TienePaginaTextoDigital(PdfPage pagina)
    {
        var secuencia = ContentReader.ReadContent(pagina);
        return Aplanar(secuencia).OfType<COperator>().Any(operador => OperadoresDeTexto.Contains(operador.OpCode.Name));
    }

    /// <summary>Los operadores de contenido pueden anidarse (p. ej. dentro de un bloque BT/ET) — se recorre en profundidad.</summary>
    private static IEnumerable<CObject> Aplanar(CSequence secuencia)
    {
        foreach (var objeto in secuencia)
        {
            yield return objeto;
            if (objeto is CSequence interna)
            {
                foreach (var hijo in Aplanar(interna))
                    yield return hijo;
            }
        }
    }
}
