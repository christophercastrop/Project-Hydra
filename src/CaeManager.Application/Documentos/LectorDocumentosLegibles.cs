using CaeManager.Application.Common;
using CaeManager.Application.Proyectos;
using CaeManager.Domain.Documentos;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Documentos;

public record ResumenDocumentoLegible(
    Guid Id, Guid TipoDocumentoId, Guid? TrabajadorId, Guid? EmpresaId,
    DateOnly? FechaVencimiento, EstadoVigenciaDocumento EstadoVigencia);

/// <summary>Lee en lote los Documentos que el usuario actual puede abrir en su ficha.</summary>
public interface ILectorDocumentosLegibles
{
    /// <summary>Incluye el historial citado por Id y los Documentos operativos de los titulares indicados.</summary>
    Task<IReadOnlyList<ResumenDocumentoLegible>> CargarAsync(
        IReadOnlyCollection<Guid> documentoIds, IReadOnlyCollection<Guid> trabajadorIds,
        IReadOnlyCollection<Guid> empresaIds, CancellationToken cancellationToken);
}

public sealed class LectorDocumentosLegibles(
    IDocumentosQueryContext documentosContext, IProyectosQueryContext proyectosContext, IAlcanceDatosService alcanceDatos)
    : ILectorDocumentosLegibles
{
    public async Task<IReadOnlyList<ResumenDocumentoLegible>> CargarAsync(
        IReadOnlyCollection<Guid> documentoIds, IReadOnlyCollection<Guid> trabajadorIds,
        IReadOnlyCollection<Guid> empresaIds, CancellationToken cancellationToken)
    {
        var idsDeTitulares = trabajadorIds.Count == 0 && empresaIds.Count == 0
            ? []
            : await documentosContext.Documentos.Operativos()
                .Where(d => (d.TrabajadorId != null && trabajadorIds.Contains(d.TrabajadorId.Value))
                    || (d.EmpresaId != null && empresaIds.Contains(d.EmpresaId.Value)))
                .Select(d => d.Id)
                .ToListAsync(cancellationToken);

        var legibles = await alcanceDatos.DocumentosLegiblesAsync(
            documentoIds.Union(idsDeTitulares).ToList(), documentosContext, proyectosContext, cancellationToken);
        if (legibles.Count == 0) return [];

        return await documentosContext.Documentos
            .Where(d => legibles.Contains(d.Id))
            .Select(d => new ResumenDocumentoLegible(
                d.Id, d.TipoDocumentoId, d.TrabajadorId, d.EmpresaId, d.FechaVencimiento, d.EstadoVigencia))
            .ToListAsync(cancellationToken);
    }
}
