using CaeManager.Application.Common;
using CaeManager.Application.Comunicaciones.Presencia;
using CaeManager.Application.Plataforma;
using CaeManager.Application.Tenants.Encargo;
using MediatR;

namespace CaeManager.Application.Comunicaciones.Queries.ComprobarPresenciaEnConversacion;

/// <summary>
/// Con qué identidad se puede figurar ahora en una conversación, o <c>null</c> si no se puede: no existe, ya no se alcanza, no
/// se sabe quién mira o se mira desde una Sesión Privilegiada, que no es una persona del equipo gestionando el hilo. Se pregunta
/// al entrar, cada cierto tiempo y antes de enseñar quién más está.
/// </summary>
[AreaDelEncargo("Comunicaciones")]
public record ComprobarPresenciaEnConversacionQuery(Guid ConversacionId) : IRequest<IdentidadEnConversacion?>;

/// <summary>
/// La visibilidad es la del detalle (<see cref="AlcanceDatosServiceExtensions.ConversacionVisibleAsync"/>). Descarta antes lo que
/// el circuito tuviera memorizado del alcance y de la Sesión Privilegiada: lo que se busca es justo lo que cambió después de abrir.
/// </summary>
public class ComprobarPresenciaEnConversacionQueryHandler(
    IComunicacionesQueryContext comunicacionesContext,
    IAlcanceDatosService alcanceDatos,
    IInvalidadorAlcance invalidadorAlcance,
    ISesionPrivilegiadaActual sesionPrivilegiada,
    ITenantActual tenantActual,
    ICurrentUserService usuarioActual,
    IActorAuditoria actorAuditoria)
    : IRequestHandler<ComprobarPresenciaEnConversacionQuery, IdentidadEnConversacion?>
{
    public async Task<IdentidadEnConversacion?> Handle(
        ComprobarPresenciaEnConversacionQuery request, CancellationToken cancellationToken)
    {
        var sesion = await sesionPrivilegiada.RevalidarAsync(cancellationToken);
        invalidadorAlcance.Invalidar();
        if (sesion is not null)
            return null;

        if (tenantActual.TenantId is not { } tenantId || await usuarioActual.ObtenerUsuarioActualIdAsync() is not { } usuarioId)
            return null;
        var actor = await actorAuditoria.ObtenerAsync();
        if (actor.ActorRealUsuarioId is null)
            return null;

        return await RepartoAdjuntos.ConversacionVisibleAsync(comunicacionesContext, alcanceDatos, request.ConversacionId, cancellationToken)
            ? new IdentidadEnConversacion(tenantId, usuarioId, actor)
            : null;
    }
}
