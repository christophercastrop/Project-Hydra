using CaeManager.Application.Common;
using CaeManager.Application.Comunicaciones;
using CaeManager.Application.Integraciones;
using CaeManager.Domain.Comunicaciones;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Visitas;

/// <summary>La conversación de la que nació una Visita (<c>Visita.ConversacionOrigenId</c>) y cuándo se creó la Visita.</summary>
public sealed record OrigenDeVisita(Guid VisitaId, Guid ConversacionId, DateTime CreadaEnUtc);

/// <summary>
/// Ver una Visita no da acceso a sus correos: por cada Visita, el hilo donde están hoy los mensajes de los que nació, y solo
/// si quien consulta puede abrirlo. La comparten las lecturas que enlazan una Visita con su conversación (las visitas
/// anteriores de Centro 360 y Visita 360) para que la regla sea una sola.
/// <para>
/// Sale solo con el módulo Comunicaciones abierto (<see cref="IDisponibilidadComunicaciones"/>), a la lista cerrada de roles
/// de la bandeja (<see cref="AccesoATriage.Roles"/>; el rol Cliente no entra, y una Sesión Privilegiada sin rol de negocio
/// tampoco), con la política de nota interna y si el hilo pasa el filtro de la bandeja (<see cref="ConversacionesVisibles"/>).
/// Cuando no se cumple alguna regla, la Visita no aparece en el resultado: quien llama no puede distinguir «no hay hilo» de
/// «no puedes verlo».
/// </para>
/// </summary>
public sealed class ConversacionAbribleDeVisita(
    IComunicacionesQueryContext comunicacionesContext, IIntegracionesQueryContext integracionesContext,
    IAlcanceDatosService alcanceDatos, ICurrentUserService usuarioActual, ITenantActual tenantActual,
    IDisponibilidadComunicaciones comunicacionesDisponibles, IPoliticaNotaInterna politicaNotaInterna)
{
    /// <summary>
    /// Vínculos que se siguen como mucho desde un hilo, y por tanto consultas como mucho. Cada vínculo lo hace una persona al
    /// unir dos hilos del mismo asunto: lo normal es uno, y una cadena de cinco ya no es un uso real. Al llegar al tope no se
    /// sabe si el hilo se volvió a vincular, así que no se enlaza.
    /// </summary>
    public const int MaximoVinculos = 5;

    private sealed record Vinculo(Guid Id, Guid Origen, Guid Destino, DateTime FechaUtc);

    /// <summary>
    /// Si quien consulta puede abrir algún hilo, antes de mirar cuál. Lista cerrada de roles: el rol Cliente no entra en la
    /// bandeja, y una Sesión Privilegiada sin rol de negocio tampoco.
    /// </summary>
    public async Task<bool> PuedeAbrirAlgunoAsync(CancellationToken cancellationToken) =>
        comunicacionesDisponibles.EstaActivo
        && await usuarioActual.ObtenerRolEfectivoAsync() is { } rol && AccesoATriage.Roles.Contains(rol)
        && await politicaNotaInterna.PuedeLeerAsync(cancellationToken);

    /// <summary>Por Visita, el hilo abrible. Las Visitas sin hilo abrible no aparecen.</summary>
    public async Task<IReadOnlyDictionary<Guid, Guid>> ResolverAsync(
        IReadOnlyCollection<OrigenDeVisita> origenes, CancellationToken cancellationToken)
    {
        if (origenes.Count == 0 || !await PuedeAbrirAlgunoAsync(cancellationToken))
            return new Dictionary<Guid, Guid>();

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
