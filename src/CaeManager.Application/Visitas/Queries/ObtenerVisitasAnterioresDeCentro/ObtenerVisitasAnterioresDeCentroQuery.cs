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
/// bandeja (<see cref="AccesoATriage.Roles"/>, <see cref="ConversacionesVisibles"/>) y el módulo abierto; si no puede, la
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

        var hoy = DiaDeNegocio.Hoy();
        var visitas = await visitasContext.Visitas
            .Where(v => v.CentroId == request.CentroId && (v.FechaFin < hoy || v.EstaCancelada))
            .OrderByDescending(v => v.FechaInicio).ThenByDescending(v => v.FechaFin).ThenBy(v => v.Id)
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

        var conversacionesAbribles = await ConversacionesAbriblesAsync(
            visitas.Where(v => v.ConversacionOrigenId is not null)
                .Select(v => new OrigenDeVisita(v.Id, v.ConversacionOrigenId!.Value, v.CreadoEnUtc)).ToList(),
            cancellationToken);

        // Participación prevista no acredita asistencia. Tampoco se deduce quién gestionó la Visita.
        return visitas.Select(v => new VisitaAnteriorDeCentroDto(v.Id, v.FechaInicio, v.FechaFin,
            v.EstaCancelada, v.DocumentacionGestionadaEnUtc is not null,
            participantes.Where(t => t.VisitaId == v.Id).Select(t => $"{t.Nombre} {t.Apellidos}").ToList(),
            conversacionesAbribles.TryGetValue(v.Id, out var abrible) ? abrible : null)).ToList();
    }

    /// <summary>
    /// Vínculos que se siguen como mucho desde un hilo, y por tanto consultas como mucho. Cada vínculo lo hace una persona al
    /// unir dos hilos del mismo asunto: lo normal es uno, y una cadena de cinco ya no es un uso real. Al llegar al tope no se
    /// sabe si el hilo se volvió a vincular, así que no se enlaza.
    /// </summary>
    internal const int MaximoVinculos = 5;

    private sealed record OrigenDeVisita(Guid VisitaId, Guid ConversacionId, DateTime CreadaEnUtc);

    private sealed record Vinculo(Guid Id, Guid Origen, Guid Destino, DateTime FechaUtc);

    /// <summary>
    /// Ver el Centro no da acceso a sus correos: por cada Visita, el hilo donde están hoy los mensajes de los que nació, y solo
    /// si quien consulta puede abrirlo.
    /// </summary>
    private async Task<Dictionary<Guid, Guid>> ConversacionesAbriblesAsync(List<OrigenDeVisita> origenes, CancellationToken cancellationToken)
    {
        // Lista cerrada de roles: el rol Cliente no entra en la bandeja, y una Sesión Privilegiada sin rol de negocio tampoco.
        if (origenes.Count == 0 || !comunicacionesDisponibles.EstaActivo
            || await usuarioActual.ObtenerRolEfectivoAsync() is not { } rol || !AccesoATriage.Roles.Contains(rol)
            || !await politicaNotaInterna.PuedeLeerAsync(cancellationToken))
            return [];

        var vinculos = await VinculosDesdeAsync(
            origenes.Select(o => o.ConversacionId), origenes.Min(o => o.CreadaEnUtc), cancellationToken);
        var hiloDe = origenes.Select(o => (o.VisitaId, Hilo: HiloActual(o, vinculos)))
            .Where(o => o.Hilo is not null).ToDictionary(o => o.VisitaId, o => o.Hilo!.Value);

        var hilos = hiloDe.Values.Distinct().ToList();
        var visibles = await ConversacionesVisibles.FiltrarAsync(
            comunicacionesContext.Conversaciones.Where(c => hilos.Contains(c.Id)),
            alcanceDatos, usuarioActual, integracionesContext, tenantActual, exigirConexionExistente: true, cancellationToken);
        var idsVisibles = (await visibles.Select(c => c.Id).ToListAsync(cancellationToken)).ToHashSet();
        return hiloDe.Where(h => idsVisibles.Contains(h.Value)).ToDictionary(h => h.Key, h => h.Value);
    }

    /// <summary>
    /// Los vínculos que salen de esos hilos y de los hilos a los que llevan: un hilo vinculado se puede volver a vincular. Los
    /// anteriores a la primera de esas Visitas no cuentan para ninguna.
    /// </summary>
    private async Task<ILookup<Guid, Vinculo>> VinculosDesdeAsync(
        IEnumerable<Guid> hilos, DateTime desdeUtc, CancellationToken cancellationToken)
    {
        var vistos = hilos.ToHashSet();
        var porMirar = vistos.ToList();
        var vinculos = new List<Vinculo>();
        for (var nivel = 0; nivel < MaximoVinculos && porMirar.Count > 0; nivel++)
        {
            var nuevos = await comunicacionesContext.EventosConversacion
                .Where(e => e.Tipo == TipoEventoConversacion.ConversacionVinculada && e.FechaUtc >= desdeUtc && porMirar.Contains(e.ReferenciaId))
                .Select(e => new Vinculo(e.Id, e.ReferenciaId, e.ConversacionId, e.FechaUtc))
                .ToListAsync(cancellationToken);
            vinculos.AddRange(nuevos);
            porMirar = nuevos.Select(v => v.Destino).Where(vistos.Add).ToList();
        }

        return vinculos.OrderBy(v => v.FechaUtc).ToLookup(v => v.Origen);
    }

    /// <summary>
    /// Vincular mueve los mensajes que hay en ese momento. Por eso cuenta el primer vínculo posterior a la Visita, y desde ahí el
    /// primero posterior a ese: uno anterior a la Visita se llevó otros mensajes (el hilo se reabrió después).
    /// <c>null</c> si no se puede saber: dos vínculos a la vez a hilos distintos, o demasiados seguidos (<see cref="MaximoVinculos"/>).
    /// </summary>
    private static Guid? HiloActual(OrigenDeVisita origen, ILookup<Guid, Vinculo> vinculos)
    {
        var (hilo, desde) = (origen.ConversacionId, origen.CreadaEnUtc);
        var usados = new HashSet<Guid>();
        while (usados.Count < MaximoVinculos)
        {
            var posteriores = vinculos[hilo].Where(v => v.FechaUtc >= desde && !usados.Contains(v.Id)).ToList();
            if (posteriores.Count == 0)
                return hilo;

            var primero = posteriores[0];
            if (posteriores.Any(v => v.FechaUtc == primero.FechaUtc && v.Destino != primero.Destino))
                return null;

            usados.Add(primero.Id);
            (hilo, desde) = (primero.Destino, primero.FechaUtc);
        }

        return null;
    }
}