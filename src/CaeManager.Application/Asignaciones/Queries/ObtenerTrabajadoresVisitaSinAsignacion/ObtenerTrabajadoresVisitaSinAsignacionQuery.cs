using CaeManager.Application.Common;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Application.Trabajadores;
using CaeManager.Application.Visitas;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Asignaciones.Queries.ObtenerTrabajadoresVisitaSinAsignacion;

/// <summary>
/// "Asignación rápida desde visita" (Project-Hydra-Negocio/tecnico/docs/ux-audit/PLAN-EJECUCION-UX.md § 0.3): trabajadores
/// que la próxima visita del centro indica que asistirán (<c>VisitaTrabajador</c>,
/// ya vinculados a un <c>Trabajador</c> real) pero sin Asignación activa en
/// ese Centro todavía — el aviso que dispara la acción "Asignar" desde el
/// acordeón.
///
/// La guarda de alcance es propia y no depende del llamador (ASVS 4.0.3 V4.2.1, OWASP API1): el Centro tiene que ser
/// visible (<see cref="AlcanceDatosServiceExtensions.CentroVisibleAsync"/>, la misma regla que
/// <c>ObtenerAsignacionesDocumentacionPorCentroQuery</c>, que pinta el mismo acordeón) y la Visita tiene que ser de ese
/// Centro. Si falla cualquiera de las dos, lista vacía, igual que «no hay nadie»: no confirma que la Visita exista. Los
/// Trabajadores de la Visita se ven por el Centro visible, no por <c>ObtenerTrabajadorIdsVisiblesAsync</c>, que exige
/// una Asignación activa y vaciaría justo la lista de los que todavía no la tienen.
/// </summary>
[AreaDelEncargo("Asignaciones")]
public record ObtenerTrabajadoresVisitaSinAsignacionQuery(Guid VisitaId, Guid CentroId)
    : IRequest<IReadOnlyList<TrabajadorSinAsignacionDto>>;

public record TrabajadorSinAsignacionDto(Guid TrabajadorId, string TrabajadorNombre);

public class ObtenerTrabajadoresVisitaSinAsignacionQueryHandler(
    IVisitasQueryContext visitasContext, ITrabajadoresQueryContext trabajadoresContext, IAsignacionesQueryContext asignacionesContext,
    IAlcanceDatosService alcanceDatos)
    : IRequestHandler<ObtenerTrabajadoresVisitaSinAsignacionQuery, IReadOnlyList<TrabajadorSinAsignacionDto>>
{
    public async Task<IReadOnlyList<TrabajadorSinAsignacionDto>> Handle(
        ObtenerTrabajadoresVisitaSinAsignacionQuery request, CancellationToken cancellationToken)
    {
        if (!await alcanceDatos.CentroVisibleAsync(request.CentroId, cancellationToken))
            return [];
        if (!await visitasContext.VisitaEsDelCentroAsync(request.VisitaId, request.CentroId, cancellationToken))
            return [];

        var trabajadorIdsDeVisita = await visitasContext.VisitasTrabajadores
            .Where(vt => vt.VisitaId == request.VisitaId)
            .Select(vt => vt.TrabajadorId)
            .ToListAsync(cancellationToken);

        if (trabajadorIdsDeVisita.Count == 0)
            return [];

        var trabajadorIdsYaAsignados = await asignacionesContext.Asignaciones
            .Where(a => a.CentroId == request.CentroId && a.FechaBaja == null && trabajadorIdsDeVisita.Contains(a.TrabajadorId))
            .Select(a => a.TrabajadorId)
            .ToListAsync(cancellationToken);

        var faltantes = trabajadorIdsDeVisita.Except(trabajadorIdsYaAsignados).ToList();
        if (faltantes.Count == 0)
            return [];

        return await trabajadoresContext.Trabajadores
            .Where(t => faltantes.Contains(t.Id))
            .OrderBy(t => t.Apellidos).ThenBy(t => t.Nombre)
            .Select(t => new TrabajadorSinAsignacionDto(t.Id, t.Nombre + " " + t.Apellidos))
            .ToListAsync(cancellationToken);
    }
}
