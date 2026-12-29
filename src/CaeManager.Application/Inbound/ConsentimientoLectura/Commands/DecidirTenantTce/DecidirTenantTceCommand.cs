using CaeManager.Application.Common;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.ConsentimientoLectura.Queries.ObtenerAvisosContratoNuevo;
using CaeManager.Application.Plataforma;
using CaeManager.Application.Tenants;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Domain.Auditoria;
using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.ConsentimientoLectura;
using FluentValidation;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Inbound.ConsentimientoLectura.Commands.DecidirTenantTce;

/// <summary>Cómo quedó la confirmación del par y cuántos contratos Pendientes de confirmar se aceptaron con ella.</summary>
public sealed record DecisionTenantTceDto(EstadoConfirmacionTenantTce Estado, int ContratosAceptados);

/// <summary>
/// El Administrador del Tenant TEC confirma (<paramref name="Confirmar"/> = true) o rechaza a un Tenant TCE: la confirmación
/// del par (<see cref="ConfirmacionTenantTce"/>, CA-22, condición C3). Un solo Command para las tres transiciones:
/// <list type="bullet">
/// <item>sin decisión vigente: <see cref="ConfirmacionTenantTce.Confirmar"/> o <see cref="ConfirmacionTenantTce.Rechazar"/>;</item>
/// <item>con la decisión contraria vigente: <see cref="ConfirmacionTenantTce.CambiarDecision"/>. Revertir un rechazo del par
/// está permitido (Chris, 2026-12-02), a diferencia del rechazo de un contrato concreto, que es final;</item>
/// <item>con la misma decisión vigente: <see cref="DecisionesTenantTecErrores.YaDecidido"/>, sin escribir.</item>
/// </list>
/// </summary>
[AreaDelEncargo("AutorizacionesLectura")]
public record DecidirTenantTceCommand(Guid TenantTceId, bool Confirmar) : ICommand<DecisionTenantTceDto>
{
    /// <summary>Desde Inicio solo cabe confirmar el par aún sin decidir y los pendientes del aviso visto.</summary>
    public AvisoContratoNuevoDto? AvisoVisto { get; init; }
}

public class DecidirTenantTceCommandValidator : AbstractValidator<DecidirTenantTceCommand>
{
    public DecidirTenantTceCommandValidator()
    {
        RuleFor(c => c.TenantTceId).NotEmpty();
    }
}

/// <summary>
/// Autoridad en <see cref="AutoridadDecisionTenantTec"/>, antes de leer nada y otra vez antes de confirmar.
/// El Tenant TCE tiene que tener algún contrato
/// de acceso en <see cref="ILectorContratosVinculadosTec"/> o ya una decisión vigente del par en el Tenant TEC (así se puede
/// cambiar la decisión aunque su línea Inbound haya caducado, sin abrir la confirmación a un Tenant arbitrario); el propio
/// Tenant se rechaza antes de leer nada.
/// <para>
/// <b>Confirmar activa los contratos que esperan.</b> Al confirmar (por primera vez o revirtiendo un rechazo), cada
/// contrato de ese Tenant TCE que la lista da Pendiente de confirmar se acepta con <see cref="IDecisorContratoAccesoTec"/>,
/// con su fila de auditoría, en la misma transacción que la confirmación. Si uno falla (la base lo deniega o lanza), no
/// queda nada escrito: ni la confirmación ni ningún contrato aceptado; el Administrador vuelve a intentarlo entero. Si uno ya
/// no espera (otro lo decidió, el Tenant TCE lo dio de baja, su línea Inbound caducó o la Participación dejó de ser visible entre la lectura y la decisión), la
/// función devuelve NULL y se salta: no es un fallo, y la confirmación del par sigue valiendo para el resto.
/// </para>
/// <para>
/// Con aviso de Inicio, cualquier discrepancia con la lectura vista cancela la operación completa, también si un
/// contrato desaparece al decidirlo. Los vencidos y cerrados quedan fuera del aviso y de su aceptación.
/// </para>
/// <para>
/// <b>Rechazar el par no rechaza contratos.</b> El rechazo del par se puede revertir y el de un contrato no: los contratos
/// Pendientes de confirmar siguen esperando y el par rechazado ya basta para que el Tenant TCE no lea (C3).
/// </para>
/// </summary>
public class DecidirTenantTceCommandHandler(
    IAutorizacionInbound autorizacionInbound,
    ISesionPrivilegiadaActual sesionPrivilegiada,
    IActorAuditoria actorAuditoria,
    ICurrentUserService currentUserService,
    ITenantActual tenantActual,
    IAdministradorDelTenantPropietario administradorDelTenant,
    ILectorContratosVinculadosTec contratosVinculados,
    IDecisionesTenantTecRepository repositorio,
    IDecisorContratoAccesoTec decisor,
    IRegistroAccesoDatoSensibleRepository auditoria,
    ITransaccionDeComando transaccion,
    IUnitOfWork unitOfWork,
    IDescarteCambiosPendientes descarteCambios,
    TimeProvider reloj,
    IConsentimientoLecturaQueryContext contexto)
    : IRequestHandler<DecidirTenantTceCommand, Result<DecisionTenantTceDto>>
{
    private const string Pendiente = "PendienteDeConfirmar";

    public async Task<Result<DecisionTenantTceDto>> Handle(DecidirTenantTceCommand request, CancellationToken cancellationToken)
    {
        var autoridad = await ComprobarAutoridadAsync(cancellationToken);
        if (autoridad.EsFallido)
            return Result.Fallo<DecisionTenantTceDto>(autoridad.Error);
        var usuarioId = autoridad.Valor;

        // El propio Tenant nunca es un Tenant TCE ajeno (lo repite el CHECK CK_ConfirmacionesTenantTce_TceAjeno).
        if (tenantActual.TenantId is not { } tenantPropio || request.TenantTceId == tenantPropio)
            return Result.Fallo<DecisionTenantTceDto>(ConsentimientoLecturaErrores.SinContratoVinculado);

        var aviso = request.AvisoVisto;
        if (aviso is not null && (!request.Confirmar || !aviso.TienePendientes || aviso.TenantTceId != request.TenantTceId
            || aviso.TenantTecId != tenantPropio || aviso.UsuarioId != usuarioId))
            return Result.Fallo<DecisionTenantTceDto>(DecisionesTenantTecErrores.DecididoALaVez);

        async Task<List<ContratoVinculadoTecDto>> LeerContratosAsync(CancellationToken ct)
        {
            var contratos = await contratosVinculados.ContratosVinculadosAsync(ct);
            var hoy = DiaDeNegocio.Hoy(reloj);
            return contratos.Where(c => c.TenantTceId == request.TenantTceId
                && (aviso is null || AvisoContratoNuevoDto.VigenteParaAvisar(c, hoy))).ToList();
        }

        async Task<bool> SigueElAvisoAsync(AvisoContratoNuevoDto esperado, List<ContratoVinculadoTecDto> contratos, CancellationToken ct) =>
            tenantActual.TenantId == tenantPropio
            && esperado.MismaLectura(AvisoContratoNuevoDto.Crear(tenantPropio, usuarioId, request.TenantTceId, contratos))
            && !await contexto.RevocacionesLecturaTenantTce.AnyAsync(
                r => r.TenantTceId == request.TenantTceId && r.RestablecidaEnUtc == null, ct);

        var sinAviso = aviso is null ? await LeerContratosAsync(cancellationToken) : null;
        var pedido = request.Confirmar ? EstadoConfirmacionTenantTce.Confirmado : EstadoConfirmacionTenantTce.Rechazado;
        var aceptados = 0;

        // La decisión vigente se lee dentro: ITransaccionDeComando puede repetir la operación, y CambiarDecision cambia
        // la fila leída.
        var resultado = await transaccion.EjecutarConRecuperacionAsync(async ct =>
        {
            aceptados = 0;
            var vigente = await repositorio.ObtenerConfirmacionVigenteAsync(request.TenantTceId, ct);
            var suyos = sinAviso ?? await LeerContratosAsync(ct);
            if (aviso is not null && (vigente is not null || !await SigueElAvisoAsync(aviso, suyos, ct)))
                return Result.Fallo(DecisionesTenantTecErrores.DecididoALaVez);
            if (suyos.Count == 0 && vigente is null)
                return Result.Fallo(ConsentimientoLecturaErrores.SinContratoVinculado);
            if (vigente?.Estado == pedido)
                return Result.Fallo(DecisionesTenantTecErrores.YaDecidido);

            var ahora = reloj.GetUtcNow().UtcDateTime;
            ConfirmacionTenantTce nueva;
            try
            {
                nueva = vigente is null
                    ? request.Confirmar
                        ? ConfirmacionTenantTce.Confirmar(request.TenantTceId, usuarioId, ahora)
                        : ConfirmacionTenantTce.Rechazar(request.TenantTceId, usuarioId, ahora)
                    : vigente.CambiarDecision(usuarioId, ahora);
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
            {
                return Result.Fallo(DecisionesTenantTecErrores.Invalido(ex.Message));
            }

            repositorio.AgregarConfirmacion(nueva);
            try
            {
                await unitOfWork.SaveChangesAsync(ct);
            }
            catch (DbUpdateException excepcion) when (ConsentimientoLecturaErrores.EsCarrera(excepcion))
            {
                // Dos decisiones a la vez: el índice único filtrado (una vigente por par) o el disparador que no deja
                // sustituir dos veces dejan pasar una.
                descarteCambios.DescartarCambiosPendientes();
                return Result.Fallo(DecisionesTenantTecErrores.DecididoALaVez);
            }

            foreach (var contrato in suyos.Where(c => request.Confirmar && c.Estado == Pendiente))
            {
                var decidido = await decisor.DecidirAsync(contrato.ContratoAccesoId, aceptar: true, ct);
                if (decidido == ResultadoDecisionContratoTec.DenegadoPorLaBase)
                    return Result.Fallo(DecisionesTenantTecErrores.SoloAdministradorConCuentaPropia);
                if (aviso is not null && decidido != ResultadoDecisionContratoTec.Aceptado)
                    return Result.Fallo(DecisionesTenantTecErrores.DecididoALaVez);
                if (decidido != ResultadoDecisionContratoTec.Aceptado)
                    continue;

                await AuditoriaDecisionContratoTec.RegistrarAsync(
                    auditoria, actorAuditoria, contrato.ContratoAccesoId, contrato.TenantTceId, decidido, ct);
                aceptados++;
            }

            // Una espera por el bloqueo de un contrato puede haber cambiado la lista, las fechas o el Centro.
            // Solo se admite el paso de los pendientes vistos a activos por esta misma operación.
            if (aviso is not null)
            {
                var esperado = aviso with
                {
                    TienePendientes = false,
                    Contratos = aviso.Contratos.Select(c => c with { PendienteDeConfirmar = false }).ToArray(),
                };
                if (!await SigueElAvisoAsync(esperado, await LeerContratosAsync(ct), ct))
                    return Result.Fallo(DecisionesTenantTecErrores.DecididoALaVez);
            }

            // El guardado y cada contrato pueden esperar a otra decisión, y mientras tanto la cuenta pudo perder el rol o desactivarse.
            // El fallo deshace la transacción.
            var autoridadAlConfirmar = await ComprobarAutoridadAsync(ct);
            if (autoridadAlConfirmar.EsFallido)
            {
                descarteCambios.DescartarCambiosPendientes();
                return Result.Fallo(autoridadAlConfirmar.Error);
            }

            if (aviso is not null && (autoridadAlConfirmar.Valor != usuarioId || tenantActual.TenantId != tenantPropio))
                return Result.Fallo(DecisionesTenantTecErrores.DecididoALaVez);

            return Result.Exito();
        }, cancellationToken);

        return resultado.EsFallido
            ? Result.Fallo<DecisionTenantTceDto>(resultado.Error)
            : Result.Exito(new DecisionTenantTceDto(pedido, aceptados));
    }

    private Task<Result<Guid>> ComprobarAutoridadAsync(CancellationToken cancellationToken) =>
        AutoridadDecisionTenantTec.ComprobarAsync(
            autorizacionInbound, sesionPrivilegiada, actorAuditoria, currentUserService, tenantActual, administradorDelTenant, cancellationToken);
}
