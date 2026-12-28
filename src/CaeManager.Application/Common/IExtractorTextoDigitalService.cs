using CaeManager.Domain.Common;

namespace CaeManager.Application.Common;

/// <summary>
/// Extrae el texto ya embebido de un PDF digital — sin IA, sin OCR (ver
/// Project-Hydra-Negocio/tecnico/docs/ARQUITECTURA-IA-DOCUMENTAL.md, Caso 1: "PDF con texto digital →
/// extracción directa, no ejecutar OCR"). Solo tiene sentido llamarlo sobre
/// páginas que <see cref="IClasificadorDocumentoService"/> ya determinó
/// como <see cref="TipoContenidoDocumento.Digital"/> — sobre una página
/// escaneada simplemente no habrá texto que extraer.
/// </summary>
public interface IExtractorTextoDigitalService
{
    /// <summary>Una entrada por página, en orden — necesario (no un único string concatenado) para que <see cref="ILocalizadorPaginasRelevantesService"/> pueda seleccionar solo las páginas relevantes de un documento grande antes de mandar nada a IA.</summary>
    /// <exception cref="PresupuestoMemoriaAgotadoException">Sin turno ahora para leerlo: transitorio, no se leyó nada.</exception>
    Task<Result<IReadOnlyList<string>>> ExtraerTextoPorPaginaAsync(byte[] contenidoPdf, CancellationToken cancellationToken = default);
}
