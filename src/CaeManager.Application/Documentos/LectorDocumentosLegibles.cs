using CaeManager.Domain.Documentos;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Documentos;

public record ResumenDocumentoLegible(
    Guid Id, Guid TipoDocumentoId, Guid? TrabajadorId, Guid? EmpresaId,
    DateOnly? FechaVencimiento, EstadoVigenciaDocumento EstadoVigencia)
{
    internal string? Destino { get; init; }
}

/// <summary>Lee en lote los Documentos que el usuario actual puede abrir en su ficha.</summary>
public interface ILectorDocumentosLegibles
{
    /// <summary>Incluye el historial citado por Id y los Documentos operativos de los Trabajadores y Empresas indicados.</summary>
    Task<IReadOnlyList<ResumenDocumentoLegible>> CargarAsync(
        IReadOnlyCollection<Guid> documentoIds, IReadOnlyCollection<Guid> trabajadorIds,
        IReadOnlyCollection<Guid> empresaIds, CancellationToken cancellationToken);
}

internal sealed class LectorDocumentosLegibles(
    IDocumentosQueryContext documentosContext,
    Func<IReadOnlyCollection<Guid>, CancellationToken, Task<HashSet<Guid>>> filtrarDocumentosLegibles,
    NombresDestinatariosDocumento? nombresDestinatarios = null)
    : ILectorDocumentosLegibles
{
    public async Task<IReadOnlyList<ResumenDocumentoLegible>> CargarAsync(
        IReadOnlyCollection<Guid> documentoIds, IReadOnlyCollection<Guid> trabajadorIds,
        IReadOnlyCollection<Guid> empresaIds, CancellationToken cancellationToken)
    {
        var idsDeTitulares = trabajadorIds.Count == 0 && empresaIds.Count == 0
            ? []
            // La puerta de lectura de abajo quita los específicos a quien no los ve.
            : await documentosContext.Documentos.OperativosConEspecificos(incluirlos: true)
                .Where(d => (d.TrabajadorId != null && trabajadorIds.Contains(d.TrabajadorId.Value))
                    || (d.EmpresaId != null && empresaIds.Contains(d.EmpresaId.Value)))
                .Select(d => d.Id)
                .ToListAsync(cancellationToken);

        var legibles = await filtrarDocumentosLegibles(documentoIds.Union(idsDeTitulares).ToList(), cancellationToken);
        if (legibles.Count == 0) return [];

        var documentos = await documentosContext.Documentos
            .Where(d => legibles.Contains(d.Id))
            .Select(d => new
            {
                d.Id,
                d.TipoDocumentoId,
                d.TrabajadorId,
                d.EmpresaId,
                d.FechaVencimiento,
                d.EstadoVigencia,
                d.DestinatarioTenantTceId,
                d.DestinatarioCentroTceId
            })
            .ToListAsync(cancellationToken);
        var rotulos = await NombresDestinatariosDocumento.LeerAsync(
            nombresDestinatarios, documentos.Any(d => d.DestinatarioTenantTceId.HasValue), cancellationToken);
        return documentos.Select(d => new ResumenDocumentoLegible(
            d.Id, d.TipoDocumentoId, d.TrabajadorId, d.EmpresaId, d.FechaVencimiento, d.EstadoVigencia)
        {
            Destino = rotulos.Sufijo(d.DestinatarioTenantTceId, d.DestinatarioCentroTceId)
        }).ToList();
    }
}
