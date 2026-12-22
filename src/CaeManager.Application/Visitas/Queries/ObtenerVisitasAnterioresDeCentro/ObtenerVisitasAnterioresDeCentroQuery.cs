using CaeManager.Application.Common;
using CaeManager.Application.Comunicaciones;
using CaeManager.Application.Integraciones;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Application.Trabajadores;
using CaeManager.Domain.Common;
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

    /// <summary>Solo las terminadas y no canceladas. Se filtra antes del tope.</summary>
    public bool SoloRealizadas { get; init; }

    /// <summary>
    /// Solo las que nacieron de un hilo, lo pueda abrir o no quien consulta; ninguna si no puede abrir ninguno. Se filtra antes
    /// del tope. No es pública: comparar el resultado con y sin ella diría qué Visitas nacieron de un hilo que no se puede abrir.
    /// Quien la use descarta las que vuelvan con <see cref="VisitaAnteriorDeCentroDto.ConversacionOrigenId"/> a <c>null</c>.
    /// </summary>
    internal bool SoloConHiloDeOrigen { get; init; }

    /// <summary>Visitas ya leídas, para seguir por el historial de tope en tope.</summary>
    public int Saltar { get; init; }
}

/// <param name="ConversacionOrigenId">
/// La conversación de la que nació la Visita, para volver a leer cómo se gestionó; si ese hilo se vinculó después a otro, el
/// otro, que es donde están sus mensajes. Solo viene si quien consulta puede abrirlo (<see cref="ConversacionAbribleDeVisita"/>:
/// roles y visibilidad de la bandeja, <see cref="AccesoATriage.Roles"/>, <see cref="ConversacionesVisibles"/>, y el módulo abierto); si no puede, la
/// Visita se creó a mano o no se sabe con certeza en qué hilo están los mensajes, es <c>null</c> y los casos no se distinguen.
/// </param>
public record VisitaAnteriorDeCentroDto(Guid Id, DateOnly FechaInicio, DateOnly FechaFin,
    bool EstaCancelada, bool DocumentacionGestionada, IReadOnlyList<string> Trabajadores, Guid? ConversacionOrigenId = null);

public class ObtenerVisitasAnterioresDeCentroQueryHandler(
    IVisitasQueryContext visitasContext, ITrabajadoresQueryContext trabajadoresContext, IAlcanceDatosService alcanceDatos,
    IComunicacionesQueryContext comunicacionesContext, IIntegracionesQueryContext integracionesContext,
    ICurrentUserService usuarioActual, ITenantActual tenantActual, IDisponibilidadComunicaciones comunicacionesDisponibles,
    IPoliticaNotaInterna politicaNotaInterna)
    : IRequestHandler<ObtenerVisitasAnterioresDeCentroQuery, IReadOnlyList<VisitaAnteriorDeCentroDto>>
{
    public async Task<IReadOnlyList<VisitaAnteriorDeCentroDto>> Handle(
        ObtenerVisitasAnterioresDeCentroQuery request, CancellationToken cancellationToken)
    {
        if (!await alcanceDatos.CentroVisibleAsync(request.CentroId, cancellationToken))
            return [];

        var conversacionAbrible = new ConversacionAbribleDeVisita(comunicacionesContext, integracionesContext,
            alcanceDatos, usuarioActual, tenantActual, comunicacionesDisponibles, politicaNotaInterna);
        if (request.SoloConHiloDeOrigen && !await conversacionAbrible.PuedeAbrirAlgunoAsync(cancellationToken))
            return [];

        var hoy = DiaDeNegocio.Hoy();
        var anteriores = visitasContext.Visitas
            .Where(v => v.CentroId == request.CentroId && (v.FechaFin < hoy || v.EstaCancelada));
        if (request.SoloRealizadas)
            anteriores = anteriores.Where(v => !v.EstaCancelada);
        if (request.SoloConHiloDeOrigen)
            anteriores = anteriores.Where(v => v.ConversacionOrigenId != null);
        var visitas = await anteriores
            .OrderByDescending(v => v.FechaInicio).ThenByDescending(v => v.FechaFin).ThenBy(v => v.Id)
            .Skip(request.Saltar)
            .Take(ObtenerVisitasAnterioresDeCentroQuery.Maximo)
            .Select(v => new { v.Id, v.FechaInicio, v.FechaFin, v.EstaCancelada, v.DocumentacionGestionadaEnUtc, v.ConversacionOrigenId, v.CreadoEnUtc })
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

        var conversacionesAbribles = await conversacionAbrible.ResolverAsync(
            visitas.Where(v => v.ConversacionOrigenId is not null)
                .Select(v => new OrigenDeVisita(v.Id, v.ConversacionOrigenId!.Value, v.CreadoEnUtc)).ToList(),
            cancellationToken);

        // Participación prevista no acredita asistencia. Tampoco se deduce quién gestionó la Visita.
        return visitas.Select(v => new VisitaAnteriorDeCentroDto(v.Id, v.FechaInicio, v.FechaFin,
            v.EstaCancelada, v.DocumentacionGestionadaEnUtc is not null,
            participantes.Where(t => t.VisitaId == v.Id).Select(t => $"{t.Nombre} {t.Apellidos}").ToList(),
            conversacionesAbribles.TryGetValue(v.Id, out var abrible) ? abrible : null)).ToList();
    }

}