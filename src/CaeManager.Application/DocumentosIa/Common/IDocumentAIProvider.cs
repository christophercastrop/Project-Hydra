using System.Text.Json.Serialization;
using CaeManager.Domain.Common;
using CaeManager.Domain.DocumentosIa;

namespace CaeManager.Application.DocumentosIa.Common;

/// <summary>Contrato de extracción documental y OCR de un proveedor de IA.</summary>
public interface IDocumentAIProvider
{
    /// <summary>Identificador estable del proveedor (p. ej. "anthropic") — nunca el nombre para decidir lógica, solo para registrarlo/resolverlo (ver <see cref="IDocumentAIProviderFactory"/>).</summary>
    string Codigo { get; }

    CapacidadesProveedorIa Capacidades { get; }

    /// <summary>
    /// Si este proveedor puede atender una llamada ahora mismo — en la
    /// práctica, si tiene credencial configurada. Deliberadamente separado de
    /// <see cref="Capacidades"/>: un proveedor sin API key sigue siendo capaz
    /// de OCR "en abstracto", pero incluirlo en la lista de candidatos hace
    /// que el router lo elija y falle sin haber intentado ninguno de los que
    /// sí podían responder.
    ///
    /// Sin propiedad, ni <see cref="IDocumentAIProviderFactory"/> ni el router
    /// tenían forma de distinguir "no configurado" de "configurado y caído":
    /// los tres proveedores reales declaraban sus capacidades siempre, y el
    /// primero de la lista se llevaba el trabajo aunque su clave estuviera
    /// vacía. No tiene implementación por defecto a propósito — un proveedor
    /// nuevo tiene que pronunciarse sobre cuándo está disponible, no
    /// heredarlo por descuido.
    /// </summary>
    bool EstaDisponible { get; }

    /// <summary>
    /// OCR/lectura nativa: extrae el texto plano de un archivo completo
    /// (PDF escaneado o imagen suelta — <paramref name="nombreArchivo"/> es
    /// lo que decide cómo se envía al proveedor, p. ej. como bloque
    /// "document" o "image" en Anthropic). Requiere
    /// <see cref="CapacidadesProveedorIa.OcrImagenAEscaneado"/>. El coste
    /// estimado en <see cref="TextoExtraccionDto"/> es null si el proveedor
    /// no lo puede calcular con los datos de la respuesta.
    /// </summary>
    /// <param name="alCobrarSinResultado">
    /// Recibe lo que costó una respuesta que llegó y no sirvió (cortada, vacía o con un contenido que no se interpreta): el
    /// <see cref="Result"/> fallido no lo lleva y se tiene que sumar igual al gasto. Se llama como mucho una vez y con un coste
    /// mayor que cero. Si la respuesta no dice cuántos tokens usó, o no llegó entera, el coste no se conoce y no se llama.
    /// </param>
    Task<Result<TextoExtraccionDto>> ExtraerTextoAsync(
        byte[] contenidoArchivo, string nombreArchivo, CancellationToken cancellationToken = default,
        Action<decimal>? alCobrarSinResultado = null);

    /// <summary>Extracción estructurada con confidence score a partir de texto ya disponible (digital o ya pasado por OCR). Requiere <see cref="CapacidadesProveedorIa.ExtraccionEstructurada"/>.</summary>
    /// <param name="alCobrarSinResultado">Como en <see cref="ExtraerTextoAsync"/>.</param>
    Task<Result<ExtraccionEstructuradaDto>> ExtraerEstructuradoAsync(
        string texto, string tipoEsperado, CancellationToken cancellationToken = default, Action<decimal>? alCobrarSinResultado = null);
}

/// <summary>
/// <paramref name="Campos"/> es deliberadamente un diccionario libre (no un
/// DTO tipado por tipo de documento): a diferencia de
/// <c>MetadatosDocumentoExtraidosDto</c> (Fase 38, específico de Documento
/// de Trabajador), este contrato es genérico para cualquier tipo de
/// documento CAE (póliza, recibo, certificado...) — el motor de reglas de
/// Hydra decide qué campos le importan a cada tipo, no la IA.
/// </summary>
/// <summary>
/// <paramref name="CosteEstimado"/> (en USD, null si el proveedor no lo
/// calcula) es solo un dato de auditoría — nunca un criterio de enrutado
/// (ver Project-Hydra-Negocio/tecnico/docs/ARQUITECTURA-IA-DOCUMENTAL.md § 4.2). Cada proveedor lo
/// calcula con su propia unidad de precio.
///
/// <paramref name="ModeloExacto"/> y <paramref name="RequestId"/> vienen de
/// la respuesta del proveedor, no de lo que se pidió: cuando la
/// configuración usa un alias móvil (p. ej. un "-latest"), lo que
/// hace reproducible una decisión auditada es qué versión concreta atendió
/// ESTA llamada, y eso solo lo sabe la respuesta. Null si el proveedor no
/// lo devuelve.
///
/// <paramref name="Contraste"/> no lo rellena ningún proveedor: lo calcula el
/// router sobre el texto que envió (ver <see cref="ContrasteTextoDocumento"/>)
/// y se guarda con la extracción en la caché documental. Null en una entrada
/// de caché anterior a que existiera — quien decide con él lo trata como «no
/// se pudo contrastar», nunca como «limpio».
///
/// <paramref name="PaginasSinLeer"/> tampoco lo rellena ningún proveedor: el
/// router lo fija cuando un escaneado largo no se leyó entero o cuando el OCR
/// de alguna página volvió vacío (en blanco o ilegible), y 0 significa que no
/// quedó ninguna. Se guarda en la caché, de modo que una lectura parcial
/// lo sigue siendo al repetirse desde ella.
///
/// <paramref name="EsDocumentoCae"/> es la indicación explícita del proveedor de si el documento es documentación CAE
/// (DN-K, D2, 2026-11-22). Null si no se pronunció, si respondió algo que no es un booleano o si la entrada de caché es
/// anterior a que existiera: quien decide con él lo trata como «no se sabe», nunca como «no CAE». Un «no CAE» solo
/// cuenta con <paramref name="ConfianzaGeneral"/> de 70 o más; esa regla la aplica quien lo usa, no el proveedor.
///
/// <see cref="AuditoriaId"/> es la fila de <see cref="AuditoriaExtraccionIa"/> de esta lectura, que pone el router. No se guarda
/// en la caché: servirla de ahí deja su propia fila.
/// </summary>
public record ExtraccionEstructuradaDto(
    string? TipoDetectado, IReadOnlyDictionary<string, string?> Campos, int ConfianzaGeneral, string? NotasValidacion,
    decimal? CosteEstimado = null, string? ModeloExacto = null, string? RequestId = null,
    ContrasteTextoDocumentoDto? Contraste = null, int PaginasSinLeer = 0, bool? EsDocumentoCae = null)
{
    [JsonIgnore]
    public Guid? AuditoriaId { get; init; }
}

/// <summary>
/// Resultado del paso de OCR/lectura nativa de <see cref="IDocumentAIProvider.ExtraerTextoAsync"/>:
/// el texto plano extraído y el coste estimado del paso (null si el proveedor
/// no lo calcula). Coste solo para auditoría — ver Project-Hydra-Negocio/tecnico/docs/ARQUITECTURA-IA-DOCUMENTAL.md § 4.2.
/// <see cref="ModeloExacto"/> y <see cref="RequestId"/>: mismo criterio que en
/// <see cref="ExtraccionEstructuradaDto"/> — de la respuesta, nunca de la
/// configuración solicitada.
/// </summary>
public record TextoExtraccionDto(string Texto, decimal? CosteEstimado = null, string? ModeloExacto = null, string? RequestId = null);
