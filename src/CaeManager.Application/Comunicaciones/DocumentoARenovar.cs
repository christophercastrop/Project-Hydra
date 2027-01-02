using CaeManager.Application.Documentos;
using CaeManager.Domain.Documentos;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Comunicaciones;

/// <summary>Un Documento operativo del titular y el tipo que recibe el adjunto: lo que hace falta para saber si vale hoy y ordenarlo.</summary>
internal sealed record CandidatoARenovar(
    Guid Id, EstadoVigenciaDocumento EstadoVigencia, DateOnly? FechaVencimiento, DateOnly FechaEmision, DateTime CreadoEnUtc, bool EsRenuncia,
    Guid Version)
{
    public bool ValidoHoy(DateOnly hoy) => DocumentoEfectivo.ValidoHoy(EstadoVigencia, FechaVencimiento, hoy, EsRenuncia);
}

/// <summary>
/// Qué Documento renueva un adjunto (diseño del documento efectivo, 2026-10-03, D6). Con dos o más válidos hoy del mismo
/// titular y tipo no se elige en silencio: elige la persona. En los demás casos manda la regla fija de
/// <see cref="DocumentoEfectivo"/>. La comparten el alta desde el adjunto y la lectura que ofrece las opciones, para que lo
/// que una rechaza por ambiguo sea lo que la otra enseña.
///
/// No comprueba el alcance: quien llama ya ha autorizado el destino.
/// </summary>
internal static class DocumentoARenovar
{
    /// <summary>Null indica destino ambiguo. Una lista vacía permite crear un general.</summary>
    public static async Task<List<CandidatoARenovar>?> CandidatosAsync(
        IDocumentosQueryContext documentosContext, Guid tipoDocumentoId, Guid? trabajadorId, Guid? empresaId,
        bool generalConfirmado, CancellationToken cancellationToken)
    {
        if (!generalConfirmado && await documentosContext.Documentos.ConflictosDeDestino(tipoDocumentoId, trabajadorId, empresaId).AnyAsync(cancellationToken))
            return null;

        return await documentosContext.Documentos.Operativos()
            .Where(d => d.TipoDocumentoId == tipoDocumentoId)
            .Where(d => (trabajadorId != null && d.TrabajadorId == trabajadorId)
                || (empresaId != null && d.EmpresaId == empresaId))
            .Select(d => new CandidatoARenovar(d.Id, d.EstadoVigencia, d.FechaVencimiento, d.FechaEmision, d.CreadoEnUtc, d.EsRenuncia, d.Version))
            .ToListAsync(cancellationToken);
    }

    /// <summary>Los que obligan a elegir cuando hay más de uno, con el más reciente primero.</summary>
    public static IReadOnlyList<CandidatoARenovar> Vigentes(IEnumerable<CandidatoARenovar> candidatos, DateOnly hoy) =>
        [.. Ordenar(candidatos.Where(c => c.ValidoHoy(hoy)), hoy)];

    public static CandidatoARenovar? Efectivo(IEnumerable<CandidatoARenovar> candidatos, DateOnly hoy) =>
        Ordenar(candidatos, hoy).FirstOrDefault();

    private static IOrderedEnumerable<CandidatoARenovar> Ordenar(IEnumerable<CandidatoARenovar> candidatos, DateOnly hoy) =>
        DocumentoEfectivo.Ordenar(
            candidatos, c => c.EstadoVigencia, c => c.FechaVencimiento, c => c.FechaEmision, c => c.CreadoEnUtc, c => c.Id, c => c.EsRenuncia, hoy);
}
