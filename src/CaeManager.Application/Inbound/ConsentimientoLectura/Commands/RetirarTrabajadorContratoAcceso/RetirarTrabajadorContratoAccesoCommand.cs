using CaeManager.Application.Common;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Plataforma;
using CaeManager.Application.Tenants;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.ConsentimientoLectura;
using FluentValidation;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Inbound.ConsentimientoLectura.Commands.RetirarTrabajadorContratoAcceso;

/// <summary>
/// El Administrador del Tenant TEC retira la asignación de un Trabajador a un contrato de acceso si conserva el estado
/// que vio al confirmar la retirada. Si estaba Confirmada, el Tenant TCE deja de leer los Documentos del Trabajador
/// por ese contrato
/// (<see cref="AsignacionTrabajadorContratoAcceso.Retirar"/>, una vez).
/// Volver a asignarlo es otra fila (<c>AsignarTrabajadorContratoAccesoCommand</c>).
/// </summary>
[AreaDelEncargo("AutorizacionesLectura")]
public record RetirarTrabajadorContratoAccesoCommand(Guid AsignacionId, EstadoAsignacionTrabajadorContrato EstadoVisto) : ICommand
{
    public static readonly Error EstadoCambiado = Error.Crear(
        "DecisionesTenantTec.EstadoAsignacionCambiado",
        "La asignación ha cambiado. Revisa su estado antes de volver a retirarla.");
}

public class RetirarTrabajadorContratoAccesoCommandValidator : AbstractValidator<RetirarTrabajadorContratoAccesoCommand>
{
    public RetirarTrabajadorContratoAccesoCommandValidator()
    {
        RuleFor(c => c.AsignacionId).NotEmpty();
        RuleFor(c => c.EstadoVisto).IsInEnum();
    }
}

/// <summary>
/// Autoridad en <see cref="AutoridadDecisionTenantTec"/>, antes de leer nada y otra vez antes de confirmar.
/// La asignación se busca en el Tenant activo
/// (filtro de Tenant y RLS): la de otro Tenant no existe para él y responde lo mismo que una inexistente. Retirar no exige que
/// el contrato siga vinculado ni vigente: quitar lectura siempre se puede. El disparador de inmutabilidad (una retirada, una
/// vez) cierra la carrera entre dos retiradas.
/// <para>
/// La retirada toma, dentro de su transacción y antes de guardar, el cerrojo exclusivo de la pareja contrato y Trabajador
/// (<see cref="IDecisionesTenantTecRepository.BloquearAsignacionParaRetirarAsync"/>). La emisión y la regeneración de la
/// credencial de acceso del Tenant TCE toman el mismo cerrojo compartido y comprueban la asignación después: o la credencial
/// espera a que la retirada se confirme y la ve, o la retirada espera a que la credencial se guarde.
/// </para>
/// <para>
/// La subida del Tenant TEC a un requerimiento toma el mismo cerrojo compartido y después FOR SHARE de la asignación
/// (<see cref="IBloqueoAsignacionTrabajadorContrato"/>). Una retirada anterior ya se ve al revalidar el requerimiento.
/// El marcado individual de «No aplica» del Tenant TCE toma FOR SHARE sobre la asignación mediante
/// <c>app_inbound_tce_trabajador_asignado</c>. La retirada y el marcado se esperan por la fila de la asignación.
/// </para>
/// </summary>
public class RetirarTrabajadorContratoAccesoCommandHandler(
    IAutorizacionInbound autorizacionInbound,
    ISesionPrivilegiadaActual sesionPrivilegiada,
    IActorAuditoria actorAuditoria,
    ICurrentUserService currentUserService,
    ITenantActual tenantActual,
    IAdministradorDelTenantPropietario administradorDelTenant,
    IDecisionesTenantTecRepository repositorio,
    ITransaccionDeComando transaccion,
    IUnitOfWork unitOfWork,
    IDescarteCambiosPendientes descarteCambios,
    TimeProvider reloj)
    : IRequestHandler<RetirarTrabajadorContratoAccesoCommand, Result>
{
    public async Task<Result> Handle(RetirarTrabajadorContratoAccesoCommand request, CancellationToken cancellationToken)
    {
        var autoridad = await ComprobarAutoridadAsync(cancellationToken);
        if (autoridad.EsFallido)
            return Result.Fallo(autoridad.Error);

        // La asignación se lee dentro: ITransaccionDeComando puede repetir la operación, y Retirar cambia la fila leída.
        return await transaccion.EjecutarAsync(async ct =>
        {
            var asignacion = await repositorio.ObtenerAsignacionPorIdAsync(request.AsignacionId, ct);
            if (asignacion is null)
                return Result.Fallo(DecisionesTenantTecErrores.AsignacionNoEncontrada);
            if (!asignacion.EstaVigente)
                return Result.Fallo(DecisionesTenantTecErrores.YaRetirada);

            await repositorio.BloquearAsignacionParaRetirarAsync(asignacion.ContratoAccesoId, asignacion.TrabajadorId, ct);
            // Durante la espera pudo decidir el Tenant TCE. Su decisión y la retirada se excluyen por la fila.
            asignacion = await repositorio.ReleerParaRetirarAsync(asignacion, ct);
            if (asignacion is null)
                return Result.Fallo(DecisionesTenantTecErrores.AsignacionNoEncontrada);
            if (!asignacion.EstaVigente)
                return Result.Fallo(DecisionesTenantTecErrores.YaRetirada);
            if (asignacion.Estado != request.EstadoVisto)
                return Result.Fallo(RetirarTrabajadorContratoAccesoCommand.EstadoCambiado);

            try
            {
                asignacion.Retirar(autoridad.Valor, reloj.GetUtcNow().UtcDateTime);
            }
            catch (ArgumentException ex)
            {
                return Result.Fallo(DecisionesTenantTecErrores.Invalido(ex.Message));
            }

            try
            {
                await unitOfWork.SaveChangesAsync(ct);
            }
            catch (DbUpdateException excepcion) when (ConsentimientoLecturaErrores.EsCarrera(excepcion))
            {
                // Dos retiradas a la vez: el disparador asignacion_trabajador_contrato_inmutable deja pasar una.
                descarteCambios.DescartarCambiosPendientes();
                return Result.Fallo(DecisionesTenantTecErrores.YaRetirada);
            }

            // El bloqueo y el guardado pueden esperar, y mientras tanto la cuenta pudo perder el rol o desactivarse.
            // El fallo deshace la transacción.
            var autoridadAlConfirmar = await ComprobarAutoridadAsync(ct);
            if (autoridadAlConfirmar.EsFallido)
            {
                descarteCambios.DescartarCambiosPendientes();
                return Result.Fallo(autoridadAlConfirmar.Error);
            }

            return Result.Exito();
        }, cancellationToken);
    }

    private Task<Result<Guid>> ComprobarAutoridadAsync(CancellationToken cancellationToken) =>
        AutoridadDecisionTenantTec.ComprobarAsync(
            autorizacionInbound, sesionPrivilegiada, actorAuditoria, currentUserService, tenantActual, administradorDelTenant, cancellationToken);
}
