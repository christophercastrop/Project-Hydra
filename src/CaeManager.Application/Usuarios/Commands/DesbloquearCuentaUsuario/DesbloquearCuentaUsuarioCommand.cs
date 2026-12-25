using CaeManager.Application.Common;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Domain.Common;
using MediatR;

namespace CaeManager.Application.Usuarios.Commands.DesbloquearCuentaUsuario;

/// <summary>
/// Levanta el bloqueo temporal por contraseñas fallidas de una cuenta del Tenant activo antes de que
/// venza solo (decisión de Chris del 2026-12-25).
///
/// <para>
/// <b>No es reactivar</b>: una cuenta desactivada también tiene un bloqueo, indefinido, y esta vía no lo
/// quita nunca. Lo comprueba el puerto sobre la misma lectura que escribe
/// (<see cref="IGestionCuentasUsuario.LevantarBloqueoTemporalAsync"/>). Tampoco toca la contraseña, la
/// verificación en dos pasos, las sesiones abiertas ni la cartera.
/// </para>
///
/// <para>
/// <b>Quién y sobre quién</b>: quien administra cuentas (<see cref="AutoridadSobreCuentas.PuedeGestionarCuentasAsync"/>),
/// sobre una cuenta propia del Tenant activo que no sea la suya: el bloqueo limita los intentos de adivinar una
/// contraseña, y nadie se levanta su propio límite. Las cuentas con rol de Propiedad, con la regla de Tenant de
/// <see cref="CuentasConRolDePropiedad"/>; y la de un Administrador, solo otro Administrador.
/// </para>
///
/// <para>
/// <b>Auditoría</b>: una fila sobre la cuenta con acción propia (<c>RegistroAuditoria.AccionCuentaDesbloqueada</c>)
/// y el Actor real, en la misma escritura.
/// </para>
/// </summary>
[AreaDelEncargo("Usuarios")]
public record DesbloquearCuentaUsuarioCommand(Guid UsuarioId) : ICommand;

public class DesbloquearCuentaUsuarioCommandHandler(
    IGestionCuentasUsuario cuentas,
    ICurrentUserService currentUserService,
    ITenantActual tenantActual,
    IEncargoDeAdministracionActual? encargoActual = null)
    : IRequestHandler<DesbloquearCuentaUsuarioCommand, Result>
{
    public static readonly Error PropiaCuenta = Error.Crear(
        "Usuarios.PropiaCuenta", "No puedes desbloquear tu propia cuenta. Pídeselo a otra persona que administre las cuentas.");

    public static readonly Error SoloUnAdministradorDesbloqueaAdministrador = Error.Crear(
        "Usuarios.SoloUnAdministradorDesbloqueaAdministrador",
        "Solo un Administrador de la organización puede desbloquear una cuenta Administrador.");

    public async Task<Result> Handle(DesbloquearCuentaUsuarioCommand request, CancellationToken cancellationToken)
    {
        if (!await AutoridadSobreCuentas.PuedeGestionarCuentasAsync(currentUserService))
            return Result.Fallo(AutoridadSobreCuentas.SinAutoridad);

        // Falla cerrado sin identidad: no se podría saber si la cuenta es la propia.
        if (await currentUserService.ObtenerUsuarioActualIdAsync() is not { } actorId)
            return Result.Fallo(AutoridadSobreCuentas.SinAutoridad);
        if (actorId == request.UsuarioId)
            return Result.Fallo(PropiaCuenta);

        var cuenta = await cuentas.ObtenerAsync(request.UsuarioId, cancellationToken);
        if (cuenta is null)
            return Result.Fallo(AutoridadSobreCuentas.CuentaInexistente);
        if (!cuenta.EsPropiaDelTenantActual)
            return Result.Fallo(AutoridadSobreCuentas.NoEncontrado);

        var destinoIntocable = CuentasConRolDePropiedad.VerificarDestino(
            cuenta.Roles, await currentUserService.ObtenerTenantOrigenIdAsync(), tenantActual.TenantId,
            await RolesReservadosAlTenantDeOrigen.ActuaConAutoridadDePropiedadAsync(encargoActual));
        if (destinoIntocable.EsFallido)
            return destinoIntocable;

        if (cuenta.Roles.Contains(AutoridadSobreCuentas.Administrador)
            && await currentUserService.ObtenerRolEfectivoAsync() != AutoridadSobreCuentas.Administrador)
            return Result.Fallo(SoloUnAdministradorDesbloqueaAdministrador);

        return await cuentas.LevantarBloqueoTemporalAsync(request.UsuarioId, cancellationToken);
    }
}
