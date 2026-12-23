using CaeManager.Application.Common;
using CaeManager.Application.Integraciones;
using CaeManager.Application.Notificaciones;
using CaeManager.Domain.Notificaciones;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Comunicaciones;

/// <summary>
/// Un aviso que enlaza una conversación solo se lee si la persona la ve ahora, con la regla de la bandeja
/// (<see cref="ConversacionesVisibles"/>). Los demás avisos pasan sin consultar nada.
/// </summary>
public sealed class AvisosVisibles(
    LecturaConVisibilidad lectura, IComunicacionesQueryContext comunicaciones, IAlcanceDatosService alcanceDatos,
    ICurrentUserService currentUserService, IIntegracionesQueryContext integraciones, ITenantActual tenantActual) : IAvisosVisibles
{
    public async Task<IReadOnlyList<NotificacionUsuario>> FiltrarAsync(
        IReadOnlyList<NotificacionUsuario> avisos, CancellationToken cancellationToken)
    {
        var enlazadas = avisos.Select(a => EnlaceAConversacion.ConversacionDe(a.UrlAccion)).OfType<Guid>().Distinct().ToList();
        if (enlazadas.Count == 0) return avisos;

        var visibles = await lectura.EjecutarAsync<List<Guid>>(
            dentro => VisiblesAsync(enlazadas, dentro), [], cancellationToken);
        return avisos
            .Where(a => EnlaceAConversacion.ConversacionDe(a.UrlAccion) is not { } conversacion || visibles.Contains(conversacion))
            .ToList();
    }

    private async Task<List<Guid>> VisiblesAsync(List<Guid> enlazadas, CancellationToken cancellationToken)
    {
        // La Dirección CAE recibe el aviso de todo caso crítico, también el de un buzón personal cuyo hilo no puede abrir.
        // Solo ella: otro perfil con acceso total (Administrador, Consulta) sigue la regla de la bandeja.
        if (await currentUserService.ObtenerRolEfectivoAsync() == "DireccionCae"
            && await alcanceDatos.TieneAccesoTotalAsync(cancellationToken))
            return enlazadas;

        var conversaciones = await ConversacionesVisibles.FiltrarAsync(
            comunicaciones.Conversaciones.Where(c => enlazadas.Contains(c.Id)),
            alcanceDatos, currentUserService, integraciones, tenantActual, cancellationToken);
        return await conversaciones.Select(c => c.Id).ToListAsync(cancellationToken);
    }
}
