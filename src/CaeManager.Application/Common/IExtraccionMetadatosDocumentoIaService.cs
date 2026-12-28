using CaeManager.Application.DocumentosIa.Common;
using CaeManager.Domain.Common;

namespace CaeManager.Application.Common;

/// <summary>
/// Lectura por IA de metadatos de un Documento (fecha de emisión, fecha de
/// vencimiento si aparece explícita, presencia de firma, tipo aparente) con
/// un nivel de confianza general — ver VerificacionIaDocumentoService, que
/// la usa para comparar lo detectado contra lo que introdujo el usuario y
/// decidir si hace falta revisión humana. Mismo patrón "inerte por
/// defecto" que IExtraccionTrabajadoresIaService: sin ApiKey configurada,
/// no hay verificación automática y la subida del documento sigue
/// funcionando igual.
/// </summary>
public interface IExtraccionMetadatosDocumentoIaService
{
    /// <summary>
    /// <paramref name="documentoId"/>: el Documento que se está verificando —
    /// se propaga a <c>IDocumentAIRouterService.ProcesarAsync</c> para que la
    /// auditoría de esta extracción quede enlazada a él (MACRO_PLAN § 6.6).
    /// </summary>
    Task<Result<MetadatosDocumentoExtraidosDto>> ExtraerAsync(
        byte[] contenidoPdf, string nombreTipoDocumento, Guid? documentoId = null, CancellationToken cancellationToken = default);
}

/// <summary>
/// <paramref name="ConfianzaGeneral"/> es 0-100. Las fechas y la firma
/// pueden venir a null cuando la IA no puede determinarlas con certeza
/// razonable — nunca se inventan (ver prompt maestro del Issue #19).
/// <paramref name="Contraste"/> es lo que una regla determinista puede afirmar
/// del texto del documento, sin el modelo (ver <see cref="ContrasteTextoDocumento"/>);
/// null cuando no se pudo calcular, que para decidir cuenta como «no contrastado».
/// <paramref name="PaginasSinLeer"/> son las páginas que ni la IA ni el contraste
/// vieron (ver <see cref="ExtraccionEstructuradaDto.PaginasSinLeer"/>).
/// <paramref name="NombreTitularDetectado"/> es el nombre de la persona a la que se refiere el documento, tal como lo
/// leyó la IA; null si no leyó ninguno. Solo se coteja con el Trabajador (<c>CotejoTitularDocumento</c>): no se guarda en
/// la revisión ni en su motivo, pero sí forma parte de la extracción en caché (<c>ExtraccionIaCache</c>), como los demás
/// campos leídos.
/// <paramref name="NombreEmpleadorDetectado"/> y <paramref name="IdentificadorEmpleadorDetectado"/> son la razón social y la
/// identificación fiscal de quien emplea a esa persona según el documento; null si no las dice. Solo se cotejan con la
/// Empresa del Trabajador (<c>CotejoEmpleadorDocumento</c>): en la revisión solo queda la alerta y, como el nombre
/// anterior, forman parte de la extracción en caché.
/// <paramref name="AuditoriaId"/> es la fila de auditoría de esta lectura, y no de otra del mismo Documento.
/// </summary>
public record MetadatosDocumentoExtraidosDto(
    string? TipoDetectado,
    DateOnly? FechaEmisionDetectada,
    DateOnly? FechaVencimientoDetectada,
    bool? TieneFirma,
    int ConfianzaGeneral,
    string? NotasValidacion,
    ContrasteTextoDocumentoDto? Contraste = null,
    int PaginasSinLeer = 0,
    string? NombreTitularDetectado = null,
    string? NombreEmpleadorDetectado = null,
    string? IdentificadorEmpleadorDetectado = null,
    Guid? AuditoriaId = null);
