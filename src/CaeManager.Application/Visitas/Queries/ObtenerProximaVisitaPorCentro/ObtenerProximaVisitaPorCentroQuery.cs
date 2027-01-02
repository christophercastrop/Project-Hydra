using CaeManager.Application.Tenants.Encargo;
using CaeManager.Domain.Common;
using CaeManager.Application.Common;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Visitas.Queries.ObtenerProximaVisitaPorCentro;

/// <summary>
/// Alimenta el badge "Visita dd/mm–dd/mm" del acordeón de Centro 360
/// (Project-Hydra-Negocio/tecnico/docs/ux-audit/PLAN-EJECUCION-UX.md § 0.3) — proyección de Visitas, sin modelo nuevo.
/// Para cada Centro de Trabajo con Visitas activas devuelve todas las Visitas
/// sin cancelar cuya fecha de fin es hoy o posterior. Las ordena por fecha de
/// fin ascendente y, en caso de empate, por fecha de inicio ascendente.
///
/// <para>
/// Solo de los Centros visibles (<see cref="IAlcanceDatosService.ObtenerCentroIdsVisiblesAsync"/>): los Ids que llegan
/// son los de la lista que pinta la página, no autoridad. Es una petición de Outbound (área Visitas), así que a un
/// Tenant solo Inbound con el papel de Tenant de origen el alcance no le da ningún Centro y la respuesta sale vacía,
/// aunque la llame <c>/centros</c>, que es del Núcleo (hallazgo de la segunda opinión sobre la PR #2379).
/// </para>
/// </summary>
[AreaDelEncargo("Visitas")]
public record ObtenerProximaVisitaPorCentroQuery(IReadOnlyList<Guid> CentroIds)
    : IRequest<IReadOnlyDictionary<Guid, IReadOnlyList<VisitaResumenDto>>>;

/// <param name="TrabajadoresCount">Cuántos VisitaTrabajador tiene la visita — alimenta la ventana de contexto del badge (§ 3.7 del blueprint de Centro 360), antes solo mostraba fechas.</param>
public record VisitaResumenDto(Guid VisitaId, DateOnly FechaInicio, DateOnly FechaFin, int TrabajadoresCount);

public class ObtenerProximaVisitaPorCentroQueryHandler(IVisitasQueryContext visitasContext, IAlcanceDatosService alcanceDatos)
    : IRequestHandler<ObtenerProximaVisitaPorCentroQuery, IReadOnlyDictionary<Guid, IReadOnlyList<VisitaResumenDto>>>
{
    public async Task<IReadOnlyDictionary<Guid, IReadOnlyList<VisitaResumenDto>>> Handle(
        ObtenerProximaVisitaPorCentroQuery request, CancellationToken cancellationToken)
    {
        if (request.CentroIds.Count == 0)
            return new Dictionary<Guid, IReadOnlyList<VisitaResumenDto>>();

        // null es sin restricción; una lista, solo esos Centros (vacía: ninguno).
        IReadOnlyList<Guid> centroIds = request.CentroIds;
        if (await alcanceDatos.ObtenerCentroIdsVisiblesAsync(cancellationToken) is { } visibles)
            centroIds = request.CentroIds.Intersect(visibles).ToList();
        if (centroIds.Count == 0)
            return new Dictionary<Guid, IReadOnlyList<VisitaResumenDto>>();

        var hoy = DiaDeNegocio.Hoy();

        var visitasActivas = await visitasContext.Visitas
            .Where(v => centroIds.Contains(v.CentroId) && !v.EstaCancelada && v.FechaFin >= hoy)
            .Select(v => new { v.Id, v.CentroId, v.FechaInicio, v.FechaFin })
            .ToListAsync(cancellationToken);

        var visitaIds = visitasActivas.Select(v => v.Id).ToList();
        var trabajadoresPorVisita = await visitasContext.VisitasTrabajadores
            .Where(vt => visitaIds.Contains(vt.VisitaId))
            .GroupBy(vt => vt.VisitaId)
            .Select(g => new { VisitaId = g.Key, Count = g.Count() })
            .ToDictionaryAsync(g => g.VisitaId, g => g.Count, cancellationToken);

        // Cada Visita conserva su intervalo (DDL-035, OD-18). Unirlos podría incluir días sin Visita.
        return visitasActivas
            .GroupBy(v => v.CentroId)
            .ToDictionary(
                g => g.Key,
                g => (IReadOnlyList<VisitaResumenDto>)g
                    .OrderBy(v => v.FechaFin).ThenBy(v => v.FechaInicio)
                    .Select(v => new VisitaResumenDto(v.Id, v.FechaInicio, v.FechaFin, trabajadoresPorVisita.GetValueOrDefault(v.Id)))
                    .ToList());
    }
}
