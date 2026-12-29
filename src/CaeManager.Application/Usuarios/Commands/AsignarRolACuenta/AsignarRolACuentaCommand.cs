using CaeManager.Application.Clientes;
using CaeManager.Application.Common;
using CaeManager.Application.Operaciones;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Domain.Common;
using MediatR;

namespace CaeManager.Application.Usuarios.Commands.AsignarRolACuenta;

/// <summary>
/// Asigna un rol a una cuenta del Tenant activo que entró por SSO y espera uno (la
/// pestaña «Pendientes» de /roles). P1-I2: antes lo hacía <c>Roles.razor.cs</c>
/// contra <c>UserManager</c>, con la autorización en la página.
///
/// <para>
/// <b>Quién</b>: solo un Administrador, por su rol efectivo (la página exige el
/// mismo rol), así que cumple ya la regla del 2026-10-30 de que solo un Administrador
/// concede Administrador (<see cref="AutoridadSobreCuentas.VerificarConcesionDeAdministradorAsync"/>).
/// Administrador y Dirección CAE solo se conceden desde el Tenant de origen de quien
/// asigna (<see cref="RolesReservadosAlTenantDeOrigen"/>).
/// </para>
///
/// <para>
/// <b>Propiedad antes que búsqueda</b>: un Operador CAE externo delegado se ve desde
/// el Tenant propietario, pero su cuenta es de otra organización y su rol se
/// gobierna allí. Antes se recuperaba por Guid sin mirar el TenantId, y el Id de
/// un usuario de otro Tenant bastaba para cambiarle el rol; por eso la propiedad
/// se comprueba antes de leer la cuenta.
/// </para>
///
/// <para>
/// <b>Solo a una cuenta sin rol</b>: <c>AddToRoleAsync</c> añade sin quitar, y la
/// invariante es exactamente un rol por cuenta. Con dos pestañas de /roles abiertas,
/// la segunda asignación sobre una lista desfasada dejaba dos roles, que
/// <c>[Authorize(Roles = …)]</c> suma. Cambiar el rol de una cuenta que ya lo tiene
/// es <c>EditarUsuarioCommand</c> (revisión puente de P1-I2).
/// </para>
/// </summary>
[AreaDelEncargo("Usuarios")]
public record AsignarRolACuentaCommand(Guid UsuarioId, string Rol, Guid Version) : ICommand<CuentaConRolAsignado>;

/// <summary>Lo que la pantalla necesita para avisar al titular por correo.</summary>
public record CuentaConRolAsignado(Guid UsuarioId, string NombreCompleto, string Email);

public class AsignarRolACuentaCommandHandler(
    IGestionCuentasUsuario cuentas,
    ICurrentUserService currentUserService,
    ITenantActual tenantActual,
    ITransaccionDeComando transaccion,
    IAsignacionAutomaticaDePrincipal asignacionAutomatica,
    IAdministradoresDelTenant administradores,
    IBloqueoCarteraUsuario bloqueoCartera,
    IEncargoDeAdministracionActual? encargoActual = null)
    : IRequestHandler<AsignarRolACuentaCommand, Result<CuentaConRolAsignado>>
{
    public static readonly Error RolNoAsignado = Error.Crear(
        "Usuarios.RolNoAsignado",
        "No pudimos asignar el rol: la cartera de tu organización cambió mientras tanto. Vuelve a intentarlo.");

    public static readonly Error CuentaConRol = Error.Crear(
        "Usuarios.CuentaConRol", "Esta cuenta ya tiene un rol asignado; recargamos la lista.");

    public async Task<Result<CuentaConRolAsignado>> Handle(AsignarRolACuentaCommand request, CancellationToken cancellationToken)
    {
        if (await currentUserService.ObtenerRolEfectivoAsync() != AutoridadSobreCuentas.Administrador)
            return Result.Fallo<CuentaConRolAsignado>(AutoridadSobreCuentas.SinAutoridad);

        // Que el <select> solo ofrezca roles válidos no impide enviar otra cosa: sin
        // esto, AddToRoleAsync aceptaría cualquier nombre que exista en AspNetRoles.
        if (!AutoridadSobreCuentas.RolesExistentes.Contains(request.Rol))
            return Result.Fallo<CuentaConRolAsignado>(AutoridadSobreCuentas.RolDesconocido);

        var origen = await currentUserService.ObtenerTenantOrigenIdAsync();
        var rolAsignable = RolesReservadosAlTenantDeOrigen.Verificar(request.Rol, origen, tenantActual.TenantId,
            await RolesReservadosAlTenantDeOrigen.ActuaConAutoridadDePropiedadAsync(encargoActual));
        if (rolAsignable.EsFallido)
            return Result.Fallo<CuentaConRolAsignado>(rolAsignable.Error);

        if (!await cuentas.EsPropiaDelTenantActualAsync(request.UsuarioId, cancellationToken))
            return Result.Fallo<CuentaConRolAsignado>(AutoridadSobreCuentas.NoEncontrado);

        var cuenta = await cuentas.ObtenerAsync(request.UsuarioId, cancellationToken);
        if (cuenta is null)
            return Result.Fallo<CuentaConRolAsignado>(AutoridadSobreCuentas.NoEncontrado);

        // La cuenta destino tiene rol de Propiedad: solo la toca quien actúa en su propio
        // Tenant de origen (primer acto excluido del Encargo de administración, D-8).
        var destinoIntocable = CuentasConRolDePropiedad.VerificarDestino(
            cuenta.Roles, await currentUserService.ObtenerTenantOrigenIdAsync(), tenantActual.TenantId,
            await RolesReservadosAlTenantDeOrigen.ActuaConAutoridadDePropiedadAsync(encargoActual));
        if (destinoIntocable.EsFallido)
            return Result.Fallo<CuentaConRolAsignado>(destinoIntocable.Error);

        if (cuenta.Roles.Count > 0)
            return Result.Fallo<CuentaConRolAsignado>(CuentaConRol);

        if (!VersionCuenta.Coincide(request.Version, cuenta.Version))
            return Result.Fallo<CuentaConRolAsignado>(VersionCuenta.Modificada);

        // Primer usuario elegible (ADR-011 § 2.7, enmienda 2026-10-08, punto 4): si con este rol
        // la cuenta es la única elegible de su Operador CAE, recibe en la misma transacción las
        // operaciones sin principal.
        var puedeSerElegible = origen is not null
            && origen == tenantActual.TenantId
            && EscaladoDePrincipalDeCartera.Niveles.Contains(request.Rol);

        var resultado = await transaccion.EjecutarConcesionAsync(async ct =>
        {
            if (request.Rol == AutoridadSobreCuentas.Administrador && tenantActual.TenantId is { } tenantId)
                await administradores.BloquearAsync(tenantId, ct);
            await bloqueoCartera.BloquearExclusivoAsync(request.UsuarioId, ct);
            var actual = await cuentas.ObtenerAsync(request.UsuarioId, ct);
            if (actual is null || !actual.EsPropiaDelTenantActual)
                return Result.Fallo(AutoridadSobreCuentas.NoEncontrado);
            if (!VersionCuenta.Coincide(request.Version, actual.Version))
                return Result.Fallo(VersionCuenta.Modificada);
            if (actual.Roles.Count > 0)
                return Result.Fallo(CuentaConRol);

            var asignado = await cuentas.AsignarRolAsync(request.UsuarioId, request.Rol, request.Version, ct);
            if (asignado.EsFallido || !puedeSerElegible)
                return asignado;

            return await asignacionAutomatica.AlPrimerElegibleAsync(request.UsuarioId, origen!.Value, ct)
                ? Result.Exito()
                : Result.Fallo(RolNoAsignado);
        }, cancellationToken);
        return resultado.EsFallido
            ? Result.Fallo<CuentaConRolAsignado>(resultado.Error)
            : Result.Exito(new CuentaConRolAsignado(cuenta.Id, cuenta.NombreCompleto, cuenta.Email));
    }
}
