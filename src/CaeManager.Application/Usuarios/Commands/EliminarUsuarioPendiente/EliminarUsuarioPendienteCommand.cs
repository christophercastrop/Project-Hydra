using CaeManager.Application.Clientes;
using CaeManager.Application.Common;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Domain.Common;
using MediatR;

namespace CaeManager.Application.Usuarios.Commands.EliminarUsuarioPendiente;

/// <summary>
/// Borra una cuenta del Tenant activo que sigue <b>pendiente de activación</b>
/// (P1-I2: antes lo hacía <c>Usuarios.razor.cs</c> contra <c>UserManager</c>). Sin
/// contraseña ni login externo nunca hubo sesión, así que no hay historial de la
/// persona que perder. Una cuenta ya activada no se borra desde aquí: qué pasa con
/// lo que creó o le asignaron es otra decisión de producto, y para eso existe
/// desactivar.
///
/// <para>
/// Tampoco se borra una cuenta pendiente con una Asignación de Cartera vigente
/// (revisión de Codex): <c>AsignacionCartera.UsuarioId</c> no lleva FK hacia la
/// cuenta, y la baja la dejaría apuntando a un Id sin cuenta resoluble. Lo mismo vale para
/// el responsable de un buzón. Se comprueba otra vez dentro de la transacción, tras el
/// candado exclusivo de <see cref="IBloqueoCarteraUsuario"/>: quien nombra responsable
/// retiene el compartido hasta confirmar, así que aquí se ve lo que haya confirmado y lo
/// que llegue después ya no encuentra la cuenta. El lado de la Asignación de Cartera solo
/// queda cubierto si su vía de alta toma ese candado.
/// </para>
///
/// <para>
/// Ni la del último Administrador del Tenant, aunque siga sin activar (decisión del
/// 2026-10-30, <see cref="AutoridadSobreCuentas.VerificarQueNoEsElUltimoAdministradorAsync"/>):
/// la comprobación y el borrado van en una transacción, con el candado de los Administradores.
/// </para>
/// </summary>
[AreaDelEncargo("Usuarios")]
public record EliminarUsuarioPendienteCommand(Guid UsuarioId, Guid Version) : ICommand;

public class EliminarUsuarioPendienteCommandHandler(
    IGestionCuentasUsuario cuentas,
    ICurrentUserService currentUserService,
    ITenantActual tenantActual,
    ITransaccionDeComando transaccion,
    IAdministradoresDelTenant administradores,
    IBloqueoCarteraUsuario bloqueoCartera,
    IEncargoDeAdministracionActual? encargoActual = null)
    : IRequestHandler<EliminarUsuarioPendienteCommand, Result>
{
    public static readonly Error NoPendiente = Error.Crear(
        "Usuarios.NoPendiente",
        "Esta cuenta ya tiene contraseña o inicia sesión por SSO; no se puede eliminar desde aquí.");

    public static readonly Error CarteraVigente = Error.Crear(
        "Usuarios.CarteraVigente",
        "Esta persona ya tiene empresas asignadas; reasígnalas o retíralas antes de eliminar la cuenta.");

    public async Task<Result> Handle(EliminarUsuarioPendienteCommand request, CancellationToken cancellationToken)
    {
        if (!await AutoridadSobreCuentas.PuedeGestionarCuentasAsync(currentUserService))
            return Result.Fallo(AutoridadSobreCuentas.SinAutoridad);

        if (await currentUserService.ObtenerUsuarioActualIdAsync() == request.UsuarioId)
            return Result.Fallo(Error.Crear("Usuarios.PropiaCuenta", "No puedes eliminar tu propia cuenta."));

        var cuenta = await cuentas.ObtenerAsync(request.UsuarioId, cancellationToken);
        if (cuenta is null || !cuenta.EsPropiaDelTenantActual)
            return Result.Fallo(AutoridadSobreCuentas.NoEncontrado);

        // La cuenta destino tiene rol de Propiedad: solo la toca quien actúa en su propio
        // Tenant de origen (primer acto excluido del Encargo de administración, D-8).
        var destinoIntocable = CuentasConRolDePropiedad.VerificarDestino(
            cuenta.Roles, await currentUserService.ObtenerTenantOrigenIdAsync(), tenantActual.TenantId,
            await RolesReservadosAlTenantDeOrigen.ActuaConAutoridadDePropiedadAsync(encargoActual));
        if (destinoIntocable.EsFallido)
            return destinoIntocable;

        if (!VersionCuenta.Coincide(request.Version, cuenta.Version))
            return Result.Fallo(VersionCuenta.Modificada);
        if (!cuenta.PendienteActivacion)
            return Result.Fallo(NoPendiente);

        if (await cuentas.TieneVinculoOperativoAsync(request.UsuarioId, cancellationToken))
            return Result.Fallo(CarteraVigente);

        var resultado = await transaccion.EjecutarAsync(async ct =>
        {
            var quedaAdministrador = await AutoridadSobreCuentas.VerificarQueNoEsElUltimoAdministradorAsync(
                request.UsuarioId, tenantActual.TenantId, administradores, ct);
            if (quedaAdministrador.EsFallido)
                return quedaAdministrador;

            await bloqueoCartera.BloquearExclusivoAsync(request.UsuarioId, ct);
            if (await cuentas.TieneVinculoOperativoAsync(request.UsuarioId, ct))
                return Result.Fallo(CarteraVigente);

            // Al eliminar la cuenta también desaparece su rol por cascada.
            var actual = await cuentas.ObtenerAsync(request.UsuarioId, ct);
            if (actual is null || !actual.EsPropiaDelTenantActual)
                return Result.Fallo(AutoridadSobreCuentas.NoEncontrado);
            if (!VersionCuenta.Coincide(request.Version, actual.Version))
                return Result.Fallo(VersionCuenta.Modificada);
            return await cuentas.EliminarAsync(request.UsuarioId, request.Version, ct);
        }, cancellationToken);
        if (resultado.EsExitoso
            || resultado.Error.Codigo == AutoridadSobreCuentas.NoEncontrado.Codigo
            || resultado.Error.Codigo == AutoridadSobreCuentas.UltimoAdministrador.Codigo
            || resultado.Error.Codigo == CarteraVigente.Codigo)
            return resultado;

        // Se activó entre la comprobación de arriba y la escritura: mismo desenlace.
        if (resultado.Error.Codigo == AutoridadSobreCuentas.YaNoPendiente.Codigo)
            return Result.Fallo(NoPendiente);

        return Result.Fallo(Error.Crear(resultado.Error.Codigo, $"No pudimos eliminar esta cuenta. {resultado.Error.Mensaje}"));
    }
}
