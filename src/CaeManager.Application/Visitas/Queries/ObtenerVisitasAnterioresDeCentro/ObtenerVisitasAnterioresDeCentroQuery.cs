using CaeManager.Application.Common;
using CaeManager.Application.Comunicaciones;
using CaeManager.Application.Integraciones;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Application.Trabajadores;
using CaeManager.Domain.Common;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Visitas.Queries.ObtenerVisitasAnterioresDeCentro;

/// <summary>Lectura de Centro 360: visitas pasadas y canceladas, sin alterar la ventana de riesgo de las visitas activas.</summary>
[AreaDelEncargo("Visitas")]
public record ObtenerVisitasAnterioresDeCentroQuery(Guid CentroId) : IRequest<IReadOnlyList<VisitaAnteriorDeCentroDto>>;

/// <param name="ConversacionOrigenId">
/// La conversación de la que nació la Visita, para volver a leer cómo se gestionó. Solo viene si quien consulta puede abrir
/// ese hilo, con la regla de la bandeja (<see cref="ConversacionesVisibles"/>); si no puede, o la Visita se creó a mano, es
/// <c>null</c> y los dos casos no se distinguen. Si ese hilo se vinculó después a otro, sus mensajes están en el otro.
/// </param>
public record VisitaAnteriorDeCentroDto(Guid Id, DateOnly FechaInicio, DateOnly FechaFin,
    bool EstaCancelada, bool DocumentacionGestionada, IReadOnlyList<string> Trabajadores, Guid? ConversacionOrigenId = null);

public class ObtenerVisitasAnterioresDeCentroQueryHandler(
    IVisitasQueryContext visitasContext, ITrabajadoresQueryContext trabajadoresContext, IAlcanceDatosService alcanceDatos,
    IComunicacionesQueryContext comunicacionesContext, IIntegracionesQueryContext integracionesContext,
    ICurrentUserService usuarioActual, ITenantActual tenantActual)
    : IRequestHandler<ObtenerVisitasAnterioresDeCentroQuery, IReadOnlyList<VisitaAnteriorDeCentroDto>>
{
    public async Task<IReadOnlyList<VisitaAnteriorDeCentroDto>> Handle(
        ObtenerVisitasAnterioresDeCentroQuery request, CancellationToken cancellationToken)
    {
        if (!await alcanceDatos.CentroVisibleAsync(request.CentroId, cancellationToken))
            return [];

        var hoy = DiaDeNegocio.Hoy();
        var visitas = await visitasContext.Visitas
            .Where(v => v.CentroId == request.CentroId && (v.FechaFin < hoy || v.EstaCancelada))
            .OrderByDescending(v => v.FechaInicio).ThenByDescending(v => v.FechaFin).ThenBy(v => v.Id)
            .Select(v => new { v.Id, v.FechaInicio, v.FechaFin, v.EstaCancelada, v.DocumentacionGestionadaEnUtc, v.ConversacionOrigenId })
            .ToListAsync(cancellationToken);
        if (visitas.Count == 0)
            return [];

        var visitaIds = visitas.Select(v => v.Id).ToList();
        var trabajadoresVisibles = await alcanceDatos.ObtenerTrabajadorIdsVisiblesAsync(cancellationToken);
        var trabajadores = trabajadoresContext.Trabajadores;
        if (trabajadoresVisibles is not null)
            trabajadores = trabajadores.Where(t => trabajadoresVisibles.Contains(t.Id));

        var participantes = await (
            from vt in visitasContext.VisitasTrabajadores
            join t in trabajadores on vt.TrabajadorId equals t.Id
            where visitaIds.Contains(vt.VisitaId)
            orderby t.Apellidos, t.Nombre, t.Id
            select new { vt.VisitaId, t.Nombre, t.Apellidos }).ToListAsync(cancellationToken);

        var conversacionesAbribles = await ConversacionesAbriblesAsync(
            visitas.Where(v => v.ConversacionOrigenId is not null).Select(v => v.ConversacionOrigenId!.Value).Distinct().ToList(),
            cancellationToken);

        // Participación prevista no acredita asistencia. Tampoco se deduce quién gestionó la Visita.
        return visitas.Select(v => new VisitaAnteriorDeCentroDto(v.Id, v.FechaInicio, v.FechaFin,
            v.EstaCancelada, v.DocumentacionGestionadaEnUtc is not null,
            participantes.Where(t => t.VisitaId == v.Id).Select(t => $"{t.Nombre} {t.Apellidos}").ToList(),
            v.ConversacionOrigenId is { } origen && conversacionesAbribles.Contains(origen) ? origen : null)).ToList();
    }

    /// <summary>Ver el Centro no da acceso a sus correos: de las conversaciones de origen, solo las que quien consulta puede abrir.</summary>
    private async Task<HashSet<Guid>> ConversacionesAbriblesAsync(List<Guid> conversacionIds, CancellationToken cancellationToken)
    {
        // La bandeja no admite al rol Cliente, aunque el Cliente empresarial del hilo sea el suyo.
        if (conversacionIds.Count == 0 || !await alcanceDatos.OperaDesdeElLadoDeGestionAsync(cancellationToken)) return [];

        var visibles = await ConversacionesVisibles.FiltrarAsync(
            comunicacionesContext.Conversaciones.Where(c => conversacionIds.Contains(c.Id)),
            alcanceDatos, usuarioActual, integracionesContext, tenantActual, exigirConexionExistente: true, cancellationToken);
        return (await visibles.Select(c => c.Id).ToListAsync(cancellationToken)).ToHashSet();
    }
}
