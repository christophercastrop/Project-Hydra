using CaeManager.Application.Clientes;
using CaeManager.Application.Common;
using CaeManager.Application.Tenants;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Domain.Common;
using CaeManager.Domain.Notificaciones;
using CaeManager.Domain.Operaciones;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace CaeManager.Application.Operaciones.IncorporacionCartera.Commands;

/// <summary>
/// Revoca una solicitud aceptada. El Coordinador CAE del mismo Operador CAE
/// solo puede revocarla si la Asignación de Cartera vinculada sigue vigente,
/// con el mismo criterio que la bandeja. Si ha perdido vigencia, devuelve <c>NoEncontrada</c>.
/// El Gestor CAE puede revocar su propia solicitud aceptada con independencia
/// de la vigencia de la Asignación de Cartera. En ambos casos se exige una cuenta
/// activa con su rol en el Operador CAE.
///
/// <para>
/// En el circuito de quien revoca, el alcance se invalida al terminar
/// (<see cref="InvalidacionAlcanceBehavior"/>). En un circuito <b>distinto</b>
/// ya abierto por el Gestor CAE, el alcance memoizado sigue vivo hasta que ese
/// circuito termine un Command o se cierre: mientras tanto, la lectura y los
/// Commands que autorizan con <c>IAlcanceDatosService</c> todavía ven la
/// cartera retirada. El rol efectivo dentro del workspace sí se consulta sin
/// memo. Cerrar ese hueco no depende de este Command, sino del alcance.
/// </para>
///
/// <para>
/// Si la cartera retirada era la principal de su Asignación de Operación, la marca pasa en la
/// misma transacción al Coordinador CAE de esa persona (<see cref="RelevoDePrincipalDeCartera"/>);
/// sin Coordinador CAE a quien relevar se escala (<see cref="EscaladoDePrincipalDeCartera"/>) y,
/// si no hay una sola persona a quien asignarla, o solo tiene ahí un acceso con fecha de fin, la
/// operación queda sin principal.
/// </para>
/// </summary>
[AreaDelEncargo("Operaciones")]
public record RevocarIncorporacionCarteraCommand(Guid SolicitudId) : ICommand;

public class RevocarIncorporacionCarteraCommandHandler(
    ICurrentUserService currentUserService,
    IDirectorioUsuariosService directorioUsuarios,
    ICatalogoIncorporacionCartera catalogo,
    ISolicitudIncorporacionCarteraRepository repositorio,
    INotificacionUsuarioRepository notificaciones,
    ITenantsQueryContext tenants,
    IUnitOfWork unitOfWork,
    ILogger<RevocarIncorporacionCarteraCommandHandler> logger,
    ITransaccionDeComando transaccion,
    IDirectorioDestinosCartera directorioDestinos,
    IBloqueoCarteraUsuario bloqueoCartera)
    : IRequestHandler<RevocarIncorporacionCarteraCommand, Result>
{
    public async Task<Result> Handle(RevocarIncorporacionCarteraCommand request, CancellationToken cancellationToken)
    {
        var contexto = await ContextoOperadorCae.ResolverAsync(currentUserService, directorioUsuarios, cancellationToken);
        if (contexto.EsFallido) return Result.Fallo(contexto.Error);
        var ctx = contexto.Valor;
        if (!ctx.ParticipaEnIncorporacionCartera)
            return Result.Fallo(ErroresSolicitudCartera.SinPermiso);

        using (ctx.EnOrigen())
        {
            SolicitudIncorporacionCartera? revocada = null;

            // Cierre, borrado de la fila heredada, revocación y relevo del principal, en una
            // transacción: el relevo necesita un segundo guardado (el índice único de principal
            // no es diferible) y no puede quedar la retirada hecha y el relevo a medias.
            var resultado = await transaccion.EjecutarAsync(async ct =>
            {
                var solicitud = await repositorio.ObtenerPorIdAsync(request.SolicitudId, ctx.OperadorTenantId, ct);
                if (solicitud is null || (!ctx.EsCoordinadorCae && solicitud.SolicitanteUsuarioId != ctx.UsuarioId))
                    return Result.Fallo(ErroresSolicitudCartera.NoEncontrada);

                if (solicitud.Estado != EstadoSolicitudIncorporacionCartera.Aceptada)
                    return Result.Fallo(ErroresSolicitudCartera.NoRevocable);

                // Exclusivo sobre la cartera del Gestor CAE antes de decidir si su fila heredada
                // sobra (revisión puente de la ronda 5 de B-02a): dos revocaciones de sus dos
                // carteras, o una revocación y el job de expiración, leerían cada una la otra
                // cartera como vigente y conservarían la fila sin cartera que la sostenga. Va antes
                // del compartido que ResolverRelevoAsync toma sobre el Coordinador CAE, como en
                // AsignarCarteraGestorCaeCommand.
                await bloqueoCartera.BloquearExclusivoAsync(solicitud.SolicitanteUsuarioId, ct);

                if (ctx.EsCoordinadorCae
                    && (await IncorporacionesRevocables.FiltrarAsync(catalogo, [solicitud], ct)).Count == 0)
                    return Result.Fallo(ErroresSolicitudCartera.NoEncontrada);

                var sinPrincipal = (await catalogo.ObtenerOperacionesDondeEsPrincipalAsync(
                        ctx.OperadorTenantId, solicitud.SolicitanteUsuarioId, ct))
                    .Where(o => o.AsignacionOperacionId == solicitud.AsignacionOperacionId)
                    .ToList();
                var coordinadorDeRelevo = sinPrincipal.Count == 0
                    ? null
                    : await RelevoDePrincipalDeCartera.ResolverRelevoAsync(
                        solicitud.SolicitanteUsuarioId, ctx.OperadorTenantId, directorioDestinos, directorioUsuarios, bloqueoCartera, ct);

                // Mismo motivo que al aceptar: la cartera se cierra en el Tenant
                // propietario, y el Guid sale de la solicitud ya cargada y
                // autorizada.
                using (AmbitoTenantExplicito.Establecer(solicitud.PropietarioTenantId))
                {
                    await catalogo.RetirarAsync(solicitud, ct);
                    solicitud.Revocar(ctx.UsuarioId, DateTime.UtcNow);

                    if (!await catalogo.GuardarDetectandoCarreraAsync(ct))
                        return Result.Fallo(ErroresSolicitudCartera.YaResuelta);
                }

                if (!await RelevoDePrincipalDeCartera.RelevarAsync(
                        catalogo, sinPrincipal, ctx.OperadorTenantId, coordinadorDeRelevo, ct))
                    return Result.Fallo(ErroresSolicitudCartera.YaResuelta);

                revocada = solicitud;
                return Result.Exito();
            }, cancellationToken);
            if (resultado.EsFallido)
                return resultado;

            if (revocada is { } hecha && hecha.SolicitanteUsuarioId != ctx.UsuarioId)
                await NotificarAlGestorAsync(hecha, cancellationToken);

            return Result.Exito();
        }
    }

    /// <summary>Best-effort, como en la aceptación: la revocación ya está hecha.</summary>
    private async Task NotificarAlGestorAsync(SolicitudIncorporacionCartera solicitud, CancellationToken cancellationToken)
    {
        try
        {
            var empresa = await tenants.Tenants
                .Where(t => t.Id == solicitud.PropietarioTenantId)
                .Select(t => t.Nombre)
                .FirstOrDefaultAsync(cancellationToken) ?? "la empresa";

            notificaciones.Agregar(new NotificacionUsuario(
                solicitud.SolicitanteUsuarioId,
                "Empresa retirada de tu cartera",
                $"Un Coordinador CAE ha retirado «{empresa}» de tu cartera.",
                RutasIncorporacionCartera.Bandeja,
                "Ver mis solicitudes"));

            await unitOfWork.SaveChangesAsync(cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            catalogo.DescartarPendientes();
            logger.LogWarning(
                "La incorporación a cartera {SolicitudId} se revocó, pero no se pudo avisar al Gestor CAE. {Diagnostico}",
                solicitud.Id, DiagnosticoExcepcion.Describir(ex));
        }
    }
}
