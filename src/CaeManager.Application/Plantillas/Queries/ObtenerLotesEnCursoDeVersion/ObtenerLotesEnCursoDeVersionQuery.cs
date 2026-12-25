using CaeManager.Application.Common;
using CaeManager.Application.Documentos;
using CaeManager.Application.Proyectos;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Domain.Plantillas;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Plantillas.Queries.ObtenerLotesEnCursoDeVersion;

/// <summary>
/// Los lotes de una versión que se quedaron con documentos por generar, los más recientes primero: la generación en lote
/// ocurre mientras la página está abierta (ADR-010 § 2.6) y se detiene al salir. La pantalla ofrece continuarlos.
/// </summary>
[AreaDelEncargo("Plantillas")]
public record ObtenerLotesEnCursoDeVersionQuery(Guid PlantillaDocumentoVersionId) : IRequest<IReadOnlyList<LoteEnCursoDto>>;

public record LoteEnCursoDto(Guid LoteId, DateTime CreadoEnUtc, int TotalItems, int ItemsPendientes);

public class ObtenerLotesEnCursoDeVersionQueryHandler(
    IPlantillasQueryContext plantillasContext,
    IDocumentosQueryContext documentosContext,
    IProyectosQueryContext proyectosContext,
    IAlcanceDatosService alcanceDatos)
    : IRequestHandler<ObtenerLotesEnCursoDeVersionQuery, IReadOnlyList<LoteEnCursoDto>>
{
    public async Task<IReadOnlyList<LoteEnCursoDto>> Handle(ObtenerLotesEnCursoDeVersionQuery request, CancellationToken cancellationToken)
    {
        // Proyecta a propósito, como ObtenerLoteGeneracionDocumentosQuery: Soporte TALVEG no tiene ContextoJson.
        var lotes = await plantillasContext.LotesGeneracionDocumento
            .Where(l => l.PlantillaDocumentoVersionId == request.PlantillaDocumentoVersionId && l.Estado == EstadoLoteGeneracion.EnProgreso)
            .OrderByDescending(l => l.CreadoEnUtc)
            .Select(l => new { l.Id, l.CreadoEnUtc, l.TotalItems })
            .ToListAsync(cancellationToken);
        if (lotes.Count == 0)
            return [];

        var idsLotes = lotes.Select(l => l.Id).ToList();
        var items = (await plantillasContext.ItemsGeneracionDocumento
                .Where(i => idsLotes.Contains(i.LoteGeneracionDocumentoId))
                .Select(i => new { i.LoteGeneracionDocumentoId, i.TrabajadorId, i.DocumentoGeneradoId, i.Estado })
                .ToListAsync(cancellationToken))
            .ToLookup(i => i.LoteGeneracionDocumentoId);

        // Cada lote pasa la misma puerta que su progreso, todo o nada, con los ítems leídos antes de ella: el que no se ve
        // entero no se ofrece ni se cuenta. Procesar un ítem exige además ver el Centro del lote, que está en ContextoJson y
        // aquí no se lee: si falta, ProcesarItemLoteGeneracion lo rechaza y la pantalla dice cuántos quedan sin generar.
        var visibles = new List<LoteEnCursoDto>();
        foreach (var lote in lotes)
        {
            var pendientes = items[lote.Id].Count(i => i.Estado == EstadoItemGeneracion.Pendiente);
            var instantanea = items[lote.Id].Select(i => new ItemDeLoteLeido(i.TrabajadorId, i.DocumentoGeneradoId)).ToList();
            if (pendientes > 0 && await alcanceDatos.LoteVisibleEnteroAsync(
                    lote.Id, request.PlantillaDocumentoVersionId, instantanea,
                    plantillasContext, documentosContext, proyectosContext, cancellationToken))
                visibles.Add(new LoteEnCursoDto(lote.Id, lote.CreadoEnUtc, lote.TotalItems, pendientes));
        }

        return visibles;
    }
}
