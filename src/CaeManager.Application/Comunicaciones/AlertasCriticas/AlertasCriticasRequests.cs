using CaeManager.Application.Common;
using CaeManager.Application.Comunicaciones.Deteccion;
using CaeManager.Application.Plataforma;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Domain.Common;
using CaeManager.Domain.Comunicaciones;
using CaeManager.Domain.Incidencias;
using CaeManager.Domain.Notificaciones;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Comunicaciones.AlertasCriticas;

public record AlertaCriticaDto(Guid Id, string Texto, EstadoAlertaCritica Estado, bool PuedeResolver, bool? SegundaOpinionIa, int? ConfianzaIa);
/// <summary>Devuelve la alerta Pendiente de la conversación o, si no hay, la más reciente ya resuelta.</summary>
[AreaDelEncargo("Comunicaciones")]
public record ObtenerAlertaCriticaQuery(Guid ConversacionId) : IRequest<AlertaCriticaDto?>;
/// <summary>Resuelve la alerta que se mostró (AlertaId), no «la de la conversación»: en un hilo puede haber varias a lo largo del tiempo.</summary>
[AreaDelEncargo("Comunicaciones")]
public record ResolverAlertaCriticaCommand(Guid ConversacionId, Guid AlertaId, bool ConfirmarYDerivar, Guid? IncidenciaId = null) : ICommand;
/// <summary>«Deshacer» tras «Registrar incidencia»: elimina la Incidencia, devuelve la alerta a Pendiente y retira los avisos «derivado», todo en una transacción.</summary>
[AreaDelEncargo("Comunicaciones")]
public record DeshacerDerivacionAlertaCriticaCommand(Guid ConversacionId, Guid AlertaId, Guid IncidenciaId) : ICommand;

public sealed class AccesoAlertaCritica(
    ICurrentUserService usuario,
    ISesionPrivilegiadaActual sesion,
    ITenantActual tenant,
    IComunicacionesQueryContext conversaciones,
    IAlcanceDatosService alcance,
    IDirectorioUsuariosService directorio)
{
    public async Task<bool> PuedeLeerAsync(Guid conversacionId, CancellationToken ct)
    {
        // Los roles de gestión de Comunicaciones, la misma lista que la bandeja (RolesDeTriajeParidadTests).
        if (await sesion.ObtenerAsync(ct) is not null
            || await usuario.ObtenerRolEfectivoAsync() is not { } rol || !AccesoATriage.Roles.Contains(rol)) return false;
        var conversacion = await conversaciones.Conversaciones.Where(c => c.Id == conversacionId)
            .Select(c => new { c.ClienteId, c.EmpresaId, c.ConexionIntegracionId }).FirstOrDefaultAsync(ct);
        return conversacion is not null && await alcance.ConversacionVisibleAsync(
            conversacion.ClienteId, conversacion.EmpresaId, conversacion.ConexionIntegracionId, ct);
    }

    public async Task<Guid?> PersonaQuePuedeResolverAsync(CancellationToken ct)
    {
        if (await sesion.RevalidarAsync(ct) is not null || tenant.TenantId is not { } tenantId
            || await usuario.ObtenerTenantOrigenIdAsync() != tenantId
            || await usuario.ObtenerUsuarioActualIdAsync() is not { } persona) return null;
        var rol = await usuario.ObtenerRolEfectivoAsync();
        if (rol is not ("DireccionCae" or "CoordinadorCae")) return null;
        return await directorio.EsCuentaActivaConRolAsync(persona, tenantId, rol, ct) ? persona : null;
    }
}

public sealed class ObtenerAlertaCriticaQueryHandler(
    IAlertaCriticaRepository repositorio, AccesoAlertaCritica acceso, LecturaConVisibilidad lecturaConVisibilidad)
    : IRequestHandler<ObtenerAlertaCriticaQuery, AlertaCriticaDto?>
{
    // El texto de la alerta sale de un mensaje: quién puede leerla y la alerta se leen en la misma instantánea.
    public Task<AlertaCriticaDto?> Handle(ObtenerAlertaCriticaQuery request, CancellationToken cancellationToken) =>
        lecturaConVisibilidad.EjecutarAsync(dentro => LeerAsync(request.ConversacionId, dentro), sinAcceso: null, cancellationToken);

    private async Task<AlertaCriticaDto?> LeerAsync(Guid conversacionId, CancellationToken cancellationToken)
    {
        if (!await acceso.PuedeLeerAsync(conversacionId, cancellationToken)) return null;
        var alerta = await repositorio.ObtenerVigentePorConversacionAsync(conversacionId, cancellationToken);
        return alerta is null ? null : new(alerta.Id, alerta.TextoDisparador, alerta.Estado,
            alerta.Estado == EstadoAlertaCritica.Pendiente && await acceso.PersonaQuePuedeResolverAsync(cancellationToken) is not null,
            alerta.SegundaOpinionIa, alerta.ConfianzaIa);
    }
}

public sealed class ResolverAlertaCriticaCommandHandler(
    IAlertaCriticaRepository repositorio, AccesoAlertaCritica acceso,
    AlertaCriticaService avisos, IIncidenciaRepository incidencias, IAlcanceDatosService alcance,
    IConversacionRepository conversaciones, IUnitOfWork unitOfWork, IDescarteCambiosPendientes descarteCambios)
    : IRequestHandler<ResolverAlertaCriticaCommand, Result>
{
    private static readonly Error SinPermiso = Error.Crear(
        "AlertaCritica.SinPermiso", "Solo la Dirección CAE o el Coordinador CAE con acceso a la conversación pueden resolver la alerta.");

    public async Task<Result> Handle(ResolverAlertaCriticaCommand request, CancellationToken cancellationToken)
    {
        if (await acceso.PersonaQuePuedeResolverAsync(cancellationToken) is not { } persona
            || !await acceso.PuedeLeerAsync(request.ConversacionId, cancellationToken))
            return Result.Fallo(SinPermiso);
        // La decisión se guarda en la alerta, no en la conversación: su versión se compara aparte al guardar.
        var conversacion = await alcance.CargarActualAsync(conversaciones, request.ConversacionId, SinPermiso, cancellationToken);
        if (conversacion.EsFallido)
            return Result.Fallo(conversacion.Error);
        var alerta = await repositorio.ObtenerPorIdAsync(request.AlertaId, cancellationToken);
        if (alerta is null || alerta.ConversacionId != request.ConversacionId || alerta.Estado != EstadoAlertaCritica.Pendiente)
            return Result.Fallo(Error.Crear("AlertaCritica.NoPendiente", "La alerta ya está resuelta o no está disponible."));
        // La Incidencia que se ata debe existir en el Tenant y estar en el alcance de gestión de quien decide.
        if (request.IncidenciaId is { } incidenciaId
            && (!request.ConfirmarYDerivar || await incidencias.ObtenerPorIdAsync(incidenciaId, cancellationToken) is not { } incidencia
                || !await alcance.CentroParaGestionVisibleAsync(incidencia.CentroId, cancellationToken)))
            return Result.Fallo(Error.Crear("AlertaCritica.IncidenciaNoDisponible", "La incidencia no está disponible para esta alerta."));
        alerta.Resolver(request.ConfirmarYDerivar, persona, DateTime.UtcNow, request.IncidenciaId);
        if (request.ConfirmarYDerivar) await avisos.AvisarAsync(alerta, true, cancellationToken);
        // Si otra persona la reasigna entre medias, no se guarda nada.
        conversaciones.ExigirMismaVersionAlGuardar(conversacion.Valor);
        try
        {
            await unitOfWork.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException)
        {
            descarteCambios.DescartarCambiosPendientes();
            throw;
        }
        return Result.Exito();
    }
}

/// <summary>
/// Solo quien confirmó y derivó, y solo con la Incidencia que registró. Si entre tanto llegó otra alerta Pendiente a la misma
/// conversación, no se deshace nada: devolver esta a Pendiente rompería «una Pendiente por conversación», y eliminar solo la
/// Incidencia dejaría una alerta «derivada» sin Incidencia. La Pendiente nueva ya avisó a la Dirección CAE y a los
/// Coordinadores CAE que ven la conversación.
/// </summary>
public sealed class DeshacerDerivacionAlertaCriticaCommandHandler(
    IAlertaCriticaRepository repositorio, AccesoAlertaCritica acceso, IIncidenciaRepository incidencias,
    IAlcanceDatosService alcance, INotificacionUsuarioRepository notificaciones, IConversacionRepository conversaciones,
    IUnitOfWork unitOfWork, IDescarteCambiosPendientes descarteCambios)
    : IRequestHandler<DeshacerDerivacionAlertaCriticaCommand, Result>
{
    private static readonly Error SinPermiso = Error.Crear(
        "AlertaCritica.SinPermiso", "Solo la Dirección CAE o el Coordinador CAE con acceso a la conversación pueden deshacer la decisión.");

    public async Task<Result> Handle(DeshacerDerivacionAlertaCriticaCommand request, CancellationToken cancellationToken)
    {
        if (await acceso.PersonaQuePuedeResolverAsync(cancellationToken) is not { } persona
            || !await acceso.PuedeLeerAsync(request.ConversacionId, cancellationToken))
            return Result.Fallo(SinPermiso);
        var conversacion = await alcance.CargarActualAsync(conversaciones, request.ConversacionId, SinPermiso, cancellationToken);
        if (conversacion.EsFallido)
            return Result.Fallo(conversacion.Error);
        var alerta = await repositorio.ObtenerPorIdAsync(request.AlertaId, cancellationToken);
        if (alerta is null || alerta.ConversacionId != request.ConversacionId || alerta.Estado != EstadoAlertaCritica.ConfirmadaYDerivada
            || alerta.IncidenciaId != request.IncidenciaId || alerta.DecisionPorUsuarioId != persona)
            return Result.Fallo(Error.Crear("AlertaCritica.NoDeshacible", "Esta decisión ya no se puede deshacer."));
        if (await repositorio.ObtenerPendientePorConversacionAsync(request.ConversacionId, cancellationToken) is not null)
            return Result.Fallo(Error.Crear("AlertaCritica.OtraPendiente", "Hay otra alerta pendiente en esta conversación."));
        if (await incidencias.ObtenerPorIdAsync(request.IncidenciaId, cancellationToken) is not { } incidencia
            || !await alcance.CentroParaGestionVisibleAsync(incidencia.CentroId, cancellationToken))
            return Result.Fallo(Error.Crear("AlertaCritica.IncidenciaNoDisponible", "La incidencia no está disponible para esta alerta."));

        incidencia.MarcarComoEliminado(persona);
        alerta.DeshacerDerivacion(request.IncidenciaId, persona);
        // Las notificaciones no tienen estado «anulada»: marcarlas como leídas las quita del aviso emergente de quien aún no las vio.
        foreach (var aviso in await notificaciones.ObtenerPorEventoOrigenAsync(request.IncidenciaId, cancellationToken))
            aviso.MarcarComoLeida();
        // Si otra persona la reasigna entre medias, no se guarda nada.
        conversaciones.ExigirMismaVersionAlGuardar(conversacion.Valor);
        try
        {
            await unitOfWork.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException)
        {
            descarteCambios.DescartarCambiosPendientes();
            throw;
        }
        return Result.Exito();
    }
}
