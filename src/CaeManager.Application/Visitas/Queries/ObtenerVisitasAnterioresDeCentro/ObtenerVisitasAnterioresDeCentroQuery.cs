using CaeManager.Application.Common;
using CaeManager.Application.Comunicaciones;
using CaeManager.Application.Integraciones;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Application.Trabajadores;
using CaeManager.Domain.Common;
using CaeManager.Domain.Comunicaciones;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Visitas.Queries.ObtenerVisitasAnterioresDeCentro;

/// <summary>
/// Lectura de Centro 360: visitas pasadas y canceladas, sin alterar la ventana de riesgo de las visitas activas. Solo las
/// <see cref="Maximo"/> más recientes.
/// </summary>
[AreaDelEncargo("Visitas")]
public record ObtenerVisitasAnterioresDeCentroQuery(Guid CentroId) : IRequest<IReadOnlyList<VisitaAnteriorDeCentroDto>>
{
    public const int Maximo = 50;
}

/// <param name="ConversacionOrigenId">
/// La conversación de la que nació la Visita, para volver a leer cómo se gestionó; si ese hilo se vinculó después a otro, el
/// otro, que es donde están sus mensajes. Solo viene si quien consulta puede abrirlo, con los roles y la visibilidad de la
/// bandeja (<see cref="AccesoATriage.Roles"/>, <see cref="ConversacionesVisibles"/>) y el módulo abierto; si no puede, o la
/// Visita se creó a mano, es <c>null</c> y los casos no se distinguen.
/// </param>
public record VisitaAnteriorDeCentroDto(Guid Id, DateOnly FechaInicio, DateOnly FechaFin,
    bool EstaCancelada, bool DocumentacionGestionada, IReadOnlyList<string> Trabajadores, Guid? ConversacionOrigenId = null);

public class ObtenerVisitasAnterioresDeCentroQueryHandler(
    IVisitasQueryContext visitasContext, ITrabajadoresQueryContext trabajadoresContext, IAlcanceDatosService alcanceDatos,
    IComunicacionesQueryContext comunicacionesContext, IIntegracionesQueryContext integracionesContext,
    ICurrentUserService usuarioActual, ITenantActual tenantActual, IDisponibilidadComunicaciones comunicacionesDisponibles)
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
            .Take(ObtenerVisitasAnterioresDeCentroQuery.Maximo)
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
            v.ConversacionOrigenId is { } origen && conversacionesAbribles.TryGetValue(origen, out var abrible) ? abrible : null)).ToList();
    }

    /// <summary>
    /// Ver el Centro no da acceso a sus correos: de las conversaciones de origen, solo las que quien consulta puede abrir. Cada
    /// origen lleva a sí mismo o al hilo al que se vinculó.
    /// </summary>
    private async Task<Dictionary<Guid, Guid>> ConversacionesAbriblesAsync(List<Guid> origenes, CancellationToken cancellationToken)
    {
        // Lista cerrada de roles: el rol Cliente no entra en la bandeja, y una Sesión Privilegiada sin rol de negocio tampoco.
        if (origenes.Count == 0 || !comunicacionesDisponibles.EstaActivo
            || await usuarioActual.ObtenerRolEfectivoAsync() is not { } rol || !AccesoATriage.Roles.Contains(rol))
            return [];

        var vinculos = await comunicacionesContext.EventosConversacion
            .Where(e => e.Tipo == TipoEventoConversacion.ConversacionVinculada && origenes.Contains(e.ReferenciaId))
            .Select(e => new { Origen = e.ReferenciaId, Destino = e.ConversacionId })
            .ToListAsync(cancellationToken);
        var hiloDe = origenes.ToDictionary(id => id, id => vinculos.FirstOrDefault(v => v.Origen == id)?.Destino ?? id);

        var hilos = hiloDe.Values.Distinct().ToList();
        var visibles = await ConversacionesVisibles.FiltrarAsync(
            comunicacionesContext.Conversaciones.Where(c => hilos.Contains(c.Id)),
            alcanceDatos, usuarioActual, integracionesContext, tenantActual, exigirConexionExistente: true, cancellationToken);
        var idsVisibles = (await visibles.Select(c => c.Id).ToListAsync(cancellationToken)).ToHashSet();
        return hiloDe.Where(h => idsVisibles.Contains(h.Value)).ToDictionary(h => h.Key, h => h.Value);
    }
}