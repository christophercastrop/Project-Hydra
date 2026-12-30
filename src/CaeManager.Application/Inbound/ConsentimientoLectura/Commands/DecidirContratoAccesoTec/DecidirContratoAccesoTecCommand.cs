using CaeManager.Application.Common;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Plataforma;
using CaeManager.Application.Tenants;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Domain.Auditoria;
using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.ConsentimientoLectura;
using FluentValidation;
using MediatR;

namespace CaeManager.Application.Inbound.ConsentimientoLectura.Commands.DecidirContratoAccesoTec;

/// <summary>
/// El Administrador del Tenant TEC acepta o rechaza (<paramref name="Decision"/>) un contrato de acceso que un Tenant
/// TCE le dejó Pendiente de confirmar (B-09b; es la transición <c>ContratoAcceso.ConfirmarPorTenantContratista</c> o
/// <c>RechazarPorTenantContratista</c>, hecha por la función de la base porque el contrato es del Tenant TCE).
/// <b>Rechazar es irreversible</b>: el contrato queda Rechazado para siempre (<c>TR_ContratosAcceso_RechazoFinal</c>) y el
/// resultado lo dice (<see cref="ResultadoDecisionContratoTec.Rechazado"/>); quien llame tiene que haberlo advertido antes.
/// Por eso la decisión no es un booleano: el valor por defecto de <see cref="DecisionContratoTec"/> no decide nada, y una
/// petición que pierda el campo se rechaza en vez de rechazar el contrato para siempre.
/// </summary>
[AreaDelEncargo("AutorizacionesLectura")]
public record DecidirContratoAccesoTecCommand(Guid ContratoAccesoId, DecisionContratoTec Decision) : ICommand<ResultadoDecisionContratoTec>;

public class DecidirContratoAccesoTecCommandValidator : AbstractValidator<DecidirContratoAccesoTecCommand>
{
    public DecidirContratoAccesoTecCommandValidator()
    {
        RuleFor(c => c.ContratoAccesoId).NotEmpty();
        RuleFor(c => c.Decision).Must(d => d is DecisionContratoTec.Aceptar or DecisionContratoTec.Rechazar);
    }
}

/// <summary>
/// Autoridad en <see cref="AutoridadDecisionTenantTec"/>, antes de leer nada y otra vez antes de confirmar.
/// El contrato tiene que estar en
/// <see cref="ILectorContratosVinculadosTec"/> (vinculado con el Tenant TEC del contexto, Tenant TCE con la línea Inbound
/// vigente) y Pendiente de confirmar; si no, el mismo error para «no existe» y «no es tuyo». La transición, por
/// <see cref="IDecisorContratoAccesoTec"/>, y su fila de auditoría van en una sola transacción: si la auditoría no se
/// guarda, el contrato no cambia. Si entre la lectura y la decisión otro lo decidió o la Participación dejó de ser visible, la función devuelve NULL y se responde
/// <see cref="DecisionesTenantTecErrores.ContratoNoPendiente"/> sin escribir nada.
/// <para>
/// <b>Regla n.º 2 (R1-05, decisión de Chris del 2026-12-10, regla de negocio):</b> con el par Tenant TEC–Tenant TCE
/// rechazado (etiqueta heredada de la pantalla: «Cliente declinado»), el Administrador del Tenant TEC no acepta un contrato
/// suelto: antes confirma el par Tenant TEC–Tenant TCE (<c>DecidirTenantTceCommand</c>, que al confirmar acepta los que
/// esperan). Solo afecta a Aceptar; rechazar un contrato concreto sigue igual, y un par sin decidir no lo impide. Se
/// comprueba aquí, dentro de la transacción y con <see cref="DecisionesTenantTecErrores.ConfirmaAntesAlCliente"/>, y la
/// repite la función de la base (migración <c>ExigeParNoRechazadoYContratoAbiertoInbound</c>), que con el par rechazado no
/// acepta y devuelve NULL. Si el par se rechaza entre esta lectura y la función, la función devuelve NULL y, al volver a
/// leer el par, se responde también <see cref="DecisionesTenantTecErrores.ConfirmaAntesAlCliente"/>.
/// </para>
/// </summary>
public class DecidirContratoAccesoTecCommandHandler(
    IAutorizacionInbound autorizacionInbound,
    ISesionPrivilegiadaActual sesionPrivilegiada,
    IActorAuditoria actorAuditoria,
    ICurrentUserService currentUserService,
    ITenantActual tenantActual,
    IAdministradorDelTenantPropietario administradorDelTenant,
    ILectorContratosVinculadosTec contratosVinculados,
    IDecisionesTenantTecRepository confirmaciones,
    IDecisorContratoAccesoTec decisor,
    IRegistroAccesoDatoSensibleRepository auditoria,
    ITransaccionDeComando transaccion)
    : IRequestHandler<DecidirContratoAccesoTecCommand, Result<ResultadoDecisionContratoTec>>
{
    private const string Pendiente = "PendienteDeConfirmar";

    public async Task<Result<ResultadoDecisionContratoTec>> Handle(DecidirContratoAccesoTecCommand request, CancellationToken cancellationToken)
    {
        var autoridad = await ComprobarAutoridadAsync(cancellationToken);
        if (autoridad.EsFallido)
            return Result.Fallo<ResultadoDecisionContratoTec>(autoridad.Error);

        // También aquí, y no solo en el validador: sin esto un valor por defecto caería en el rechazo, que es final.
        if (request.Decision is not (DecisionContratoTec.Aceptar or DecisionContratoTec.Rechazar))
            return Result.Fallo<ResultadoDecisionContratoTec>(DecisionesTenantTecErrores.DecisionSinIndicar);

        var contrato = (await contratosVinculados.ContratosVinculadosAsync(cancellationToken))
            .FirstOrDefault(c => c.ContratoAccesoId == request.ContratoAccesoId);
        if (contrato is null)
            return Result.Fallo<ResultadoDecisionContratoTec>(DecisionesTenantTecErrores.ContratoNoEncontrado);
        if (contrato.Estado != Pendiente)
            return Result.Fallo<ResultadoDecisionContratoTec>(DecisionesTenantTecErrores.ContratoNoPendiente);

        var decidido = ResultadoDecisionContratoTec.NadaQueDecidir;
        var aceptar = request.Decision == DecisionContratoTec.Aceptar;
        var resultado = await transaccion.EjecutarConRecuperacionAsync(async ct =>
        {
            if (aceptar && await ParRechazadoAsync(contrato.TenantTceId, ct))
                return Result.Fallo(DecisionesTenantTecErrores.ConfirmaAntesAlCliente);

            decidido = await decisor.DecidirAsync(contrato.ContratoAccesoId, aceptar, ct);
            switch (decidido)
            {
                case ResultadoDecisionContratoTec.DenegadoPorLaBase:
                    return Result.Fallo(DecisionesTenantTecErrores.SoloAdministradorConCuentaPropia);
                case ResultadoDecisionContratoTec.PropiaActividadPendiente:
                    return Result.Fallo(DecisionesTenantTecErrores.PropiaActividadPendiente);
                case ResultadoDecisionContratoTec.NadaQueDecidir:
                    // Si el par se rechazó entre la lectura de arriba y la función, el contrato sigue esperando: se dice el
                    // motivo real y no «ya no espera tu respuesta».
                    return Result.Fallo(aceptar && await ParRechazadoAsync(contrato.TenantTceId, ct)
                        ? DecisionesTenantTecErrores.ConfirmaAntesAlCliente
                        : DecisionesTenantTecErrores.ContratoNoPendiente);
                default:
                    await AuditoriaDecisionContratoTec.RegistrarAsync(
                        auditoria, actorAuditoria, contrato.ContratoAccesoId, contrato.TenantTceId, decidido, ct);

                    // La decisión pudo esperar a otra, y mientras tanto la cuenta pudo perder el rol o desactivarse. El fallo deshace
                    // la transacción.
                    var autoridadAlConfirmar = await ComprobarAutoridadAsync(ct);
                    return autoridadAlConfirmar.EsFallido ? Result.Fallo(autoridadAlConfirmar.Error) : Result.Exito();
            }
        }, cancellationToken);

        return resultado.EsFallido
            ? Result.Fallo<ResultadoDecisionContratoTec>(resultado.Error)
            : Result.Exito(decidido);
    }

    private Task<Result<Guid>> ComprobarAutoridadAsync(CancellationToken cancellationToken) =>
        AutoridadDecisionTenantTec.ComprobarAsync(
            autorizacionInbound, sesionPrivilegiada, actorAuditoria, currentUserService, tenantActual, administradorDelTenant, cancellationToken);

    /// <summary>¿Tiene el Tenant TEC del contexto vigente un rechazo del par con <paramref name="tenantTceId"/>? (RLS por Tenant).</summary>
    private async Task<bool> ParRechazadoAsync(Guid tenantTceId, CancellationToken ct) =>
        (await confirmaciones.ObtenerConfirmacionVigenteAsync(tenantTceId, ct))?.Estado == EstadoConfirmacionTenantTce.Rechazado;
}
