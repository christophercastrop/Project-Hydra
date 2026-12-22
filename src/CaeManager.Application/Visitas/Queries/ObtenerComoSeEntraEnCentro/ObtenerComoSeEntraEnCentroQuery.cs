using CaeManager.Application.Centros;
using CaeManager.Application.Centros.Queries.ObtenerCanalesGestionDeCentro;
using CaeManager.Application.Common;
using CaeManager.Application.Comunicaciones;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Application.Visitas.Queries.ObtenerVisitasAnterioresDeCentro;
using CaeManager.Domain.Common;
using CaeManager.Domain.Comunicaciones;
using CaeManager.Domain.Visitas;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Visitas.Queries.ObtenerComoSeEntraEnCentro;

/// <summary>
/// «Cómo se entra aquí» (GD-2b): lo que ya consta sobre cómo se gestionó el acceso a un Centro. Solo lectura y solo dentro del
/// Tenant propietario actual: lo aprendido con uno no sale para otro. Nada se estima; lo que no está guardado sale a
/// <c>null</c> («no consta»).
/// <para>
/// No tiene reglas de visibilidad propias para los canales ni para las Visitas: los pide a las consultas de Centro 360
/// (<see cref="ObtenerCanalesGestionDeCentroQuery"/> y <see cref="ObtenerVisitasAnterioresDeCentroQuery"/>), así que nadie ve
/// por aquí un dato o un enlace que no vería allí. Los canales no llevan usuario ni contraseña: esos se leen aparte, con
/// auditoría. Lo que sale del correo (primer entrante del hilo y ficheros enviados) solo viaja si la Visita trae el enlace a su
/// hilo, es decir, si quien consulta puede abrirlo.
/// </para>
/// <para>
/// Todo se lee en una sola instantánea, por <see cref="LecturaConVisibilidad"/>: si el hilo cambia de Asignación de Cartera
/// mientras se consulta, la visibilidad y los adjuntos siguen siendo del mismo momento. Las consultas de Centro 360 que
/// compone van por el mismo DbContext, así que leen de esa misma instantánea.
/// </para>
/// <para>
/// Devuelve <c>null</c> si el Centro no existe en el ámbito o está fuera del alcance de quien consulta, y si la Sesión
/// Privilegiada seleccionada ya no resuelve.
/// </para>
/// </summary>
[AreaDelEncargo("Visitas")]
public record ObtenerComoSeEntraEnCentroQuery(Guid CentroId) : IRequest<ComoSeEntraEnCentroDto?>
{
    public const int MaximoHilos = 3;
}

/// <param name="Canales">Los canales anotados del Centro, el principal primero. No consta cuándo funcionó cada uno.</param>
/// <param name="UltimaVisita">La Visita terminada y no cancelada de inicio más reciente. <c>null</c>: no consta ninguna.</param>
/// <param name="UltimosHilos">
/// Los hilos abribles de las Visitas anteriores, del más reciente al más antiguo. No son todas las conversaciones del Centro:
/// solo aquellas de las que nació una Visita.
/// </param>
public record ComoSeEntraEnCentroDto(
    IReadOnlyList<CanalGestionResumenDto> Canales,
    UltimaVisitaDeCentroDto? UltimaVisita,
    IReadOnlyList<HiloDeVisitaDto> UltimosHilos)
{
    /// <summary>Siempre <c>null</c>: TALVEG no guarda cuándo autorizó el Centro, y deducirlo de los correos sería estimar.</summary>
    public TimeSpan? TiempoHastaAutorizar => null;
}

/// <param name="Trabajadores">Los previstos que quien consulta puede ver; la previsión no acredita que entraran.</param>
/// <param name="Conversacion"><c>null</c>: no consta hilo que quien consulta pueda abrir (no se distingue por qué).</param>
public record UltimaVisitaDeCentroDto(
    Guid VisitaId, DateOnly FechaInicio, DateOnly FechaFin, IReadOnlyList<string> Trabajadores,
    bool DocumentacionGestionada, ConversacionDeVisitaDto? Conversacion)
{
    /// <summary>Siempre <c>null</c>: la lista de documentos que pidió el Centro no se guarda como dato.</summary>
    public IReadOnlyList<string>? DocumentosPedidos => null;
}

/// <param name="CanalDeOrigen">Por dónde llegó la petición de la Visita. <c>null</c>: la Visita no lo registra.</param>
/// <param name="PrimerEntranteDelHiloUtc">
/// Instante del primer mensaje entrante que el hilo tiene hoy, no el que la Visita apuntó al crearse
/// (<c>Visita.FechaHoraSolicitudUtc</c>): puede haber entrado después uno más antiguo. No es necesariamente el que pidió esta
/// Visita. <c>null</c>: no consta, o el hilo no se puede atribuir a esta Visita.
/// </param>
/// <param name="AdjuntosEnviados">
/// Ficheros de los mensajes salientes de ese hilo desde ese primer entrante y hasta el último día de la Visita (sin imágenes
/// incrustadas, acuses automáticos, entregas fallidas ni mensajes que no salen de TALVEG,
/// <see cref="RemitentesSinEnvioReal"/>). Vacía no significa que no se enviara nada: lo subido a una plataforma o enviado en
/// otro hilo no está aquí. <c>null</c>: no se puede atribuir, porque no consta que el hilo sea solo de esta Visita (nació otra
/// de él, aunque se eliminara; tuvo más de una sugerencia de visita, en cualquier estado, o más de un paquete automático; o falta
/// el evento que la nombra),
/// está vinculado a otro o no consta su primer entrante.
/// </param>
public record ConversacionDeVisitaDto(
    Guid ConversacionId, CanalConversacion? CanalDeOrigen, DateTime? PrimerEntranteDelHiloUtc,
    IReadOnlyList<AdjuntoEnviadoDto>? AdjuntosEnviados);

public record AdjuntoEnviadoDto(string NombreArchivo, DateTime EnviadoEnUtc);

public record HiloDeVisitaDto(Guid ConversacionId, Guid VisitaId, DateOnly FechaInicioVisita, bool EstaCancelada);

public class ObtenerComoSeEntraEnCentroQueryHandler(
    ISender mediator, ICentrosQueryContext centrosContext, IVisitasQueryContext visitasContext,
    IComunicacionesQueryContext comunicacionesContext, IAlcanceDatosService alcanceDatos,
    LecturaConVisibilidad lecturaConVisibilidad)
    : IRequestHandler<ObtenerComoSeEntraEnCentroQuery, ComoSeEntraEnCentroDto?>
{
    public Task<ComoSeEntraEnCentroDto?> Handle(
        ObtenerComoSeEntraEnCentroQuery request, CancellationToken cancellationToken) =>
        lecturaConVisibilidad.EjecutarAsync(dentro => LeerAsync(request.CentroId, dentro), sinAcceso: null, cancellationToken);

    private async Task<ComoSeEntraEnCentroDto?> LeerAsync(Guid centroId, CancellationToken cancellationToken)
    {
        // Con alcance total, CentroVisibleAsync admite cualquier id: que exista lo decide el filtro global de Tenant y eliminados.
        if (!await alcanceDatos.CentroVisibleAsync(centroId, cancellationToken)
            || !await centrosContext.Centros.AnyAsync(c => c.Id == centroId, cancellationToken))
            return null;

        var canales = await mediator.Send(new ObtenerCanalesGestionDeCentroQuery(centroId), cancellationToken);
        var realizadas = await mediator.Send(
            new ObtenerVisitasAnterioresDeCentroQuery(centroId) { SoloRealizadas = true }, cancellationToken);
        var ultima = realizadas.Count > 0 ? realizadas[0] : null;

        return new ComoSeEntraEnCentroDto(
            canales,
            ultima is null ? null : new UltimaVisitaDeCentroDto(
                ultima.Id, ultima.FechaInicio, ultima.FechaFin, ultima.Trabajadores, ultima.DocumentacionGestionada,
                ultima.ConversacionOrigenId is { } conversacionId
                    ? await ConversacionDeAsync(ultima.Id, conversacionId, cancellationToken)
                    : null),
            await UltimosHilosAsync(centroId, cancellationToken));
    }

    /// <summary>Recorre el historial hasta reunir los hilos o agotarlo: las Visitas sin hilo abrible no ocupan sitio.</summary>
    private async Task<IReadOnlyList<HiloDeVisitaDto>> UltimosHilosAsync(Guid centroId, CancellationToken cancellationToken)
    {
        var hilos = new List<HiloDeVisitaDto>();
        for (var saltar = 0; ; saltar += ObtenerVisitasAnterioresDeCentroQuery.Maximo)
        {
            var visitas = await mediator.Send(
                new ObtenerVisitasAnterioresDeCentroQuery(centroId) { SoloConHiloDeOrigen = true, Saltar = saltar },
                cancellationToken);
            foreach (var visita in visitas)
            {
                if (visita.ConversacionOrigenId is not { } id || hilos.Any(h => h.ConversacionId == id))
                    continue;

                hilos.Add(new HiloDeVisitaDto(id, visita.Id, visita.FechaInicio, visita.EstaCancelada));
                if (hilos.Count == ObtenerComoSeEntraEnCentroQuery.MaximoHilos)
                    return hilos;
            }

            if (visitas.Count < ObtenerVisitasAnterioresDeCentroQuery.Maximo)
                return hilos;
        }
    }

    /// <summary>Solo se llama con un hilo que <see cref="ConversacionAbribleDeVisita"/> ya dio por abrible.</summary>
    private async Task<ConversacionDeVisitaDto> ConversacionDeAsync(
        Guid visitaId, Guid conversacionId, CancellationToken cancellationToken)
    {
        var visita = await visitasContext.Visitas
            .Where(v => v.Id == visitaId)
            .Select(v => new { v.ConversacionOrigenId, v.FechaFin, v.Origen, v.CreadoEnUtc })
            .FirstAsync(cancellationToken);
        CanalConversacion? canal = visita.Origen switch
        {
            OrigenVisita.Correo => CanalConversacion.Correo,
            OrigenVisita.WhatsApp => CanalConversacion.WhatsApp,
            _ => null
        };
        var sinAtribuir = new ConversacionDeVisitaDto(conversacionId, canal, null, null);

        // Con otra Visita en el hilo, o con hilos unidos, no se sabe qué envío fue para cuál.
        var hilos = new List<Guid> { conversacionId, visita.ConversacionOrigenId!.Value };
        if (await visitasContext.Visitas.AnyAsync(
                v => v.Id != visitaId && v.ConversacionOrigenId != null && hilos.Contains(v.ConversacionOrigenId.Value),
                cancellationToken)
            || !await ConstaQueElHiloEsSoloDeAsync(visitaId, visita.CreadoEnUtc, hilos, cancellationToken)
            || await comunicacionesContext.EventosConversacion.AnyAsync(
                e => e.Tipo == TipoEventoConversacion.ConversacionVinculada
                     && (hilos.Contains(e.ConversacionId) || hilos.Contains(e.ReferenciaId)),
                cancellationToken))
            return sinAtribuir;

        var primerEntrante = await comunicacionesContext.Mensajes
            .Where(m => m.ConversacionId == conversacionId && m.Direccion == DireccionMensaje.Entrante)
            .OrderBy(m => m.FechaUtc)
            .Select(m => (DateTime?)m.FechaUtc)
            .FirstOrDefaultAsync(cancellationToken);
        if (primerEntrante is not { } desde)
            return sinAtribuir;

        var hasta = DiaDeNegocio.InicioEnUtc(visita.FechaFin.AddDays(1));
        var enviados = await (
            from m in comunicacionesContext.Mensajes
            join a in comunicacionesContext.AdjuntosMensaje on m.Id equals a.MensajeId
            where m.ConversacionId == conversacionId && m.Direccion == DireccionMensaje.Saliente && !m.EsAutomatico
                && !m.Remitente.EndsWith(RemitentesSinEnvioReal.DominioReservado) && m.Remitente != RemitentesSinEnvioReal.Simulado
                && m.FechaUtc >= desde && m.FechaUtc < hasta && m.EstadoEntrega != EstadoEntregaMensaje.Fallido && !a.IsInline
            orderby m.FechaUtc, a.NombreArchivo
            select new AdjuntoEnviadoDto(a.NombreArchivo, m.FechaUtc)).ToListAsync(cancellationToken);

        return new ConversacionDeVisitaDto(conversacionId, canal, desde, enviados);
    }

    /// <summary>
    /// Si está probado que el hilo es solo de esta Visita. Falla cerrado: no busca indicios de otra, exige la prueba de esta. Una
    /// Visita eliminada no está en <c>Visitas</c> (el filtro de borrado lógico no se levanta aquí) y el evento que la nombraría se
    /// escribe después de crearla, a mejor esfuerzo; que no haya rastro de otra no prueba que no la hubiera. Hacen falta las tres:
    /// <list type="bullet">
    /// <item>el evento <see cref="TipoEventoConversacion.VisitaCreada"/> del hilo nombra a esta Visita y a ninguna otra;</item>
    /// <item>el hilo tiene una sola sugerencia de visita, en cualquier estado, y la confirmó esta Visita al crearse. Una
    /// descartada también cuenta: quien tuviera abierto el formulario pudo crear otra Visita con ella. Una confirmada antes de
    /// que esta Visita existiera la confirmó otra;</item>
    /// <item>el hilo no tiene más de un paquete documental automático. Se adjunta uno, y una sola vez, al crear cada Visita: el
    /// segundo es de otra, aunque saliera de la misma sugerencia. El paquete que envía una persona sale del buzón conectado y no
    /// cuenta. Lo que no se detecta es otra Visita posterior, de la misma sugerencia, sin evento y ya eliminada, cuando a una de
    /// las dos no se le generó paquete.</item>
    /// </list>
    /// </summary>
    private async Task<bool> ConstaQueElHiloEsSoloDeAsync(
        Guid visitaId, DateTime visitaCreadaEnUtc, List<Guid> hilos, CancellationToken cancellationToken)
    {
        var nacidas = await comunicacionesContext.EventosConversacion
            .Where(e => e.Tipo == TipoEventoConversacion.VisitaCreada && hilos.Contains(e.ConversacionId))
            .Select(e => e.ReferenciaId)
            .Distinct()
            .ToListAsync(cancellationToken);
        if (nacidas.Count != 1 || nacidas[0] != visitaId)
            return false;

        var sugerencias = await (
            from s in comunicacionesContext.SugerenciasVisitaCorreo
            join m in comunicacionesContext.Mensajes on s.MensajeId equals m.Id
            where hilos.Contains(m.ConversacionId)
            select new { s.Resolucion, s.ResueltaEnUtc }).ToListAsync(cancellationToken);
        if (sugerencias.Count != 1
            || sugerencias[0].Resolucion is not (ResolucionSugerencia.Confirmada or ResolucionSugerencia.ConfirmadaConEdicion)
            || !(sugerencias[0].ResueltaEnUtc >= visitaCreadaEnUtc))
            return false;

        return await comunicacionesContext.Mensajes.CountAsync(
            m => hilos.Contains(m.ConversacionId) && m.Direccion == DireccionMensaje.Saliente
                && m.Remitente.EndsWith(RemitentesSinEnvioReal.DominioReservado),
            cancellationToken) <= 1;
    }
}
