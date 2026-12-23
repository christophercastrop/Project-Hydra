using CaeManager.Application.Common;
using CaeManager.Application.Integraciones;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Domain.Comunicaciones;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Comunicaciones.Queries.ObtenerMensajesBuzonPersonal;

/// <summary>
/// Lista plana de mensajes entrantes del buzón personal del gestor actual (ronda de reducción de
/// ruido en Comunicaciones, patrón "buzón personal") — nunca mezclada con conversaciones de
/// Cliente, ni siquiera las de la cola de triage. Usa <see cref="ICurrentUserService"/> para
/// resolver "el mío" — no recibe el gestor como parámetro, mismo criterio que
/// <c>ObtenerConversacionesQuery.SoloAsignadasAMi</c>, para que no pueda usarse para leer el buzón
/// personal de otro gestor.
///
/// <para>
/// Falla cerrado antes de leer: sin usuario en la sesión, vacía (sin esto, el filtro por propietario
/// se traducía a <c>IS NULL</c> y traía los buzones compartidos del Tenant, que no tienen
/// propietario); y vacía también sin un rol efectivo de gestión de Comunicaciones
/// (<see cref="AccesoATriage.Roles"/>), lo que incluye el rol nulo de una Sesión Privilegiada de
/// plataforma: Soporte TALVEG no es Gestor CAE y el buzón personal del Usuario simulado no se abre
/// por aquí. No se recorta por Asignación de Cartera: el buzón es del propio usuario, y por eso la
/// Query no llama a la comprobación de cartera y sigue en la lista congelada de la red de lectura.
/// </para>
///
/// <para>
/// De quién es el buzón y sus mensajes se leen en la misma instantánea (<see cref="LecturaConVisibilidad"/>): si el buzón
/// deja de ser suyo a mitad de la lectura, no sale el correo que entre después.
/// </para>
/// </summary>
[AreaDelEncargo("Comunicaciones")]
public record ObtenerMensajesBuzonPersonalQuery : IRequest<IReadOnlyList<MensajeBuzonPersonalDto>>;

public record MensajeBuzonPersonalDto(
    Guid MensajeId, Guid ConversacionId, string Asunto, string Remitente, string CuerpoHtml, DateTime FechaUtc,
    bool EsNotificacionAutomatica, string? ProveedorPlataformaCaeNombre, MotivoRuidoMensaje Motivo);

public class ObtenerMensajesBuzonPersonalQueryHandler(
    IIntegracionesQueryContext integracionesContext, IComunicacionesQueryContext comunicacionesContext,
    IProveedoresPlataformaCaeQueryContext proveedoresContext, ICurrentUserService currentUserService,
    LecturaConVisibilidad lecturaConVisibilidad)
    : IRequestHandler<ObtenerMensajesBuzonPersonalQuery, IReadOnlyList<MensajeBuzonPersonalDto>>
{
    public Task<IReadOnlyList<MensajeBuzonPersonalDto>> Handle(
        ObtenerMensajesBuzonPersonalQuery request, CancellationToken cancellationToken) =>
        lecturaConVisibilidad.EjecutarAsync<IReadOnlyList<MensajeBuzonPersonalDto>>(LeerAsync, sinAcceso: [], cancellationToken);

    private async Task<IReadOnlyList<MensajeBuzonPersonalDto>> LeerAsync(CancellationToken cancellationToken)
    {
        if (await currentUserService.ObtenerUsuarioActualIdAsync() is not { } usuarioId) return [];
        if (await currentUserService.ObtenerRolEfectivoAsync() is not { } rol || !AccesoATriage.Roles.Contains(rol)) return [];

        var conexionIds = await integracionesContext.ConexionesIntegracion
            .Where(c => c.GestorPropietarioId == usuarioId)
            .Select(c => c.Id)
            .ToListAsync(cancellationToken);

        if (conexionIds.Count == 0) return [];

        // D6=a: al Tenant solo Inbound, solo los hilos anclados a una Empresa (AmbitoComunicacionesSoloInbound).
        var soloConEmpresa = AmbitoComunicacionesSoloInbound.Activo;
        var conversaciones = await comunicacionesContext.Conversaciones
            .Where(c => c.ConexionIntegracionId != null && conexionIds.Contains(c.ConexionIntegracionId!.Value))
            .Where(c => !soloConEmpresa || (c.ClienteId == null && c.EmpresaId != null))
            .Select(c => new { c.Id, c.Asunto })
            .ToListAsync(cancellationToken);

        if (conversaciones.Count == 0) return [];

        var conversacionIds = conversaciones.Select(c => c.Id).ToList();
        var asuntoPorConversacion = conversaciones.ToDictionary(c => c.Id, c => c.Asunto);

        var mensajes = await comunicacionesContext.Mensajes
            .Where(m => conversacionIds.Contains(m.ConversacionId) && m.Direccion == DireccionMensaje.Entrante)
            .Select(m => new { m.Id, m.ConversacionId, m.Remitente, m.CuerpoHtml, m.FechaUtc })
            .ToListAsync(cancellationToken);

        if (mensajes.Count == 0) return [];

        var mensajeIds = mensajes.Select(m => m.Id).ToList();

        var clasificaciones = await comunicacionesContext.ClasificacionesRuidoMensaje.AsNoTracking()
            .Where(c => mensajeIds.Contains(c.MensajeId))
            .ToDictionaryAsync(c => c.MensajeId, cancellationToken);

        var proveedorIds = clasificaciones.Values
            .Where(c => c.ProveedorPlataformaCaeId is not null)
            .Select(c => c.ProveedorPlataformaCaeId!.Value)
            .Distinct()
            .ToList();

        var nombresProveedor = proveedorIds.Count == 0
            ? new Dictionary<Guid, string>()
            : await proveedoresContext.ProveedoresPlataformaCae.AsNoTracking()
                .Where(p => proveedorIds.Contains(p.Id))
                .ToDictionaryAsync(p => p.Id, p => p.Nombre, cancellationToken);

        return mensajes
            .OrderByDescending(m => m.FechaUtc)
            .Select(m =>
            {
                var clasificacion = clasificaciones.GetValueOrDefault(m.Id);
                var proveedorNombre = clasificacion?.ProveedorPlataformaCaeId is { } proveedorId
                    ? nombresProveedor.GetValueOrDefault(proveedorId)
                    : null;

                return new MensajeBuzonPersonalDto(
                    m.Id, m.ConversacionId, asuntoPorConversacion.GetValueOrDefault(m.ConversacionId, string.Empty),
                    m.Remitente, m.CuerpoHtml, m.FechaUtc,
                    clasificacion?.EsNotificacionAutomatica ?? false, proveedorNombre,
                    clasificacion?.Motivo ?? MotivoRuidoMensaje.Ninguno);
            })
            .ToList();
    }
}
