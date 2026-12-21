using CaeManager.Application.Centros.Queries.ObtenerCanalesGestionDeCentro;
using CaeManager.Application.Common;
using CaeManager.Application.Comunicaciones;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Application.Visitas;
using CaeManager.Application.Visitas.Queries.ObtenerVisitasAnterioresDeCentro;
using CaeManager.Domain.Comunicaciones;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Centros.Queries.ObtenerComoSeEntraEnCentro;

/// <summary>
/// «Cómo se entra aquí» (GD-2b): lo que ya consta sobre cómo se gestionó el acceso a un Centro. Solo lectura y solo dentro del
/// Tenant propietario actual: lo aprendido con uno no sale para otro. Nada se estima; lo que no está guardado sale a
/// <c>null</c> («no consta»).
/// <para>
/// No tiene reglas de visibilidad propias para los canales ni para las Visitas: los pide a las consultas de Centro 360
/// (<see cref="ObtenerCanalesGestionDeCentroQuery"/> y <see cref="ObtenerVisitasAnterioresDeCentroQuery"/>), así que nadie ve
/// por aquí un dato o un enlace que no vería allí. Los canales no llevan usuario ni contraseña: esos se leen aparte, con
/// auditoría. Lo que sale del correo (instante de la petición y ficheros enviados) solo viaja si la Visita trae el enlace a su
/// hilo, es decir, si quien consulta puede abrirlo.
/// </para>
/// <para>
/// Devuelve <c>null</c> si el Centro no existe en el ámbito o está fuera del alcance de quien consulta.
/// </para>
/// </summary>
[AreaDelEncargo("Centros")]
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
/// <param name="Correo"><c>null</c>: no consta hilo que quien consulta pueda abrir (no se distingue por qué).</param>
public record UltimaVisitaDeCentroDto(
    Guid VisitaId, DateOnly FechaInicio, DateOnly FechaFin, IReadOnlyList<string> Trabajadores,
    bool DocumentacionGestionada, CorreoDeVisitaDto? Correo)
{
    /// <summary>Siempre <c>null</c>: la lista de documentos que pidió el Centro no se guarda como dato.</summary>
    public IReadOnlyList<string>? DocumentosPedidos => null;
}

/// <param name="SolicitadaEnUtc">Instante del mensaje que pidió la Visita.</param>
/// <param name="AdjuntosEnviados">
/// Ficheros de los mensajes salientes de ese hilo desde la petición (sin firmas incrustadas, acuses automáticos ni entregas
/// fallidas). Vacía no significa que no se enviara nada: lo subido a una plataforma o enviado en otro hilo no está aquí.
/// <c>null</c>: sin instante de petición no se puede acotar.
/// </param>
public record CorreoDeVisitaDto(
    Guid ConversacionId, DateTime? SolicitadaEnUtc, IReadOnlyList<AdjuntoEnviadoDto>? AdjuntosEnviados);

public record AdjuntoEnviadoDto(string NombreArchivo, DateTime EnviadoEnUtc);

public record HiloDeVisitaDto(Guid ConversacionId, Guid VisitaId, DateOnly FechaInicioVisita);

public class ObtenerComoSeEntraEnCentroQueryHandler(
    ISender mediator, ICentrosQueryContext centrosContext, IVisitasQueryContext visitasContext,
    IComunicacionesQueryContext comunicacionesContext, IAlcanceDatosService alcanceDatos)
    : IRequestHandler<ObtenerComoSeEntraEnCentroQuery, ComoSeEntraEnCentroDto?>
{
    public async Task<ComoSeEntraEnCentroDto?> Handle(
        ObtenerComoSeEntraEnCentroQuery request, CancellationToken cancellationToken)
    {
        // Con alcance total, CentroVisibleAsync admite cualquier id: que exista lo decide el filtro global de Tenant y eliminados.
        if (!await alcanceDatos.CentroVisibleAsync(request.CentroId, cancellationToken)
            || !await centrosContext.Centros.AnyAsync(c => c.Id == request.CentroId, cancellationToken))
            return null;

        var canales = await mediator.Send(new ObtenerCanalesGestionDeCentroQuery(request.CentroId), cancellationToken);
        var anteriores = await mediator.Send(new ObtenerVisitasAnterioresDeCentroQuery(request.CentroId), cancellationToken);

        var hilos = anteriores
            .Where(v => v.ConversacionOrigenId is not null)
            .DistinctBy(v => v.ConversacionOrigenId)
            .Take(ObtenerComoSeEntraEnCentroQuery.MaximoHilos)
            .Select(v => new HiloDeVisitaDto(v.ConversacionOrigenId!.Value, v.Id, v.FechaInicio))
            .ToList();

        // shortcut: se busca entre las Visitas anteriores que da Centro 360 (las 50 más recientes); si todas estuvieran
        // canceladas diría que no consta ninguna. Se amplía cuando algún Centro llegue a ese caso.
        var hoy = Domain.Common.DiaDeNegocio.Hoy();
        var ultima = anteriores.FirstOrDefault(v => !v.EstaCancelada && v.FechaFin < hoy);

        return new ComoSeEntraEnCentroDto(
            canales,
            ultima is null ? null : new UltimaVisitaDeCentroDto(
                ultima.Id, ultima.FechaInicio, ultima.FechaFin, ultima.Trabajadores, ultima.DocumentacionGestionada,
                ultima.ConversacionOrigenId is { } conversacionId
                    ? await CorreoAsync(ultima.Id, conversacionId, cancellationToken)
                    : null),
            hilos);
    }

    /// <summary>Solo se llama con un hilo que <see cref="ConversacionAbribleDeVisita"/> ya dio por abrible.</summary>
    private async Task<CorreoDeVisitaDto> CorreoAsync(Guid visitaId, Guid conversacionId, CancellationToken cancellationToken)
    {
        var solicitadaEnUtc = await visitasContext.Visitas
            .Where(v => v.Id == visitaId)
            .Select(v => v.FechaHoraSolicitudUtc)
            .FirstOrDefaultAsync(cancellationToken);
        if (solicitadaEnUtc is not { } desde)
            return new CorreoDeVisitaDto(conversacionId, null, null);

        var enviados = await (
            from m in comunicacionesContext.Mensajes
            join a in comunicacionesContext.AdjuntosMensaje on m.Id equals a.MensajeId
            where m.ConversacionId == conversacionId && m.Direccion == DireccionMensaje.Saliente && !m.EsAutomatico
                && m.FechaUtc >= desde && m.EstadoEntrega != EstadoEntregaMensaje.Fallido && !a.IsInline
            orderby m.FechaUtc, a.NombreArchivo
            select new AdjuntoEnviadoDto(a.NombreArchivo, m.FechaUtc)).ToListAsync(cancellationToken);

        return new CorreoDeVisitaDto(conversacionId, desde, enviados);
    }
}
