using CaeManager.Application.Clientes;
using CaeManager.Application.Common;
using CaeManager.Application.Operaciones;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Domain.Common;
using MediatR;

namespace CaeManager.Application.Usuarios.Commands.EditarUsuario;

/// <summary>
/// Edita una cuenta del Tenant activo: nombre, rol, Coordinador CAE, Cliente
/// empresarial vinculado y permiso sensible (P1-I2: antes lo hacía <c>Usuarios.razor.cs</c>
/// contra <c>UserManager</c>, con la autorización en la página).
///
/// <para>
/// <b>Propiedad, no visibilidad</b>: un Operador CAE externo delegado se ve en la
/// lista del Tenant propietario, pero su cuenta se gobierna en su organización.
/// Para él la respuesta es la misma que «no encontrado», para no revelar con un
/// mensaje distinto que el Id es de otra organización.
/// </para>
///
/// <para>
/// <b>Rol</b>: las reglas de concesión —solo un Administrador concede Administrador
/// (<see cref="AutoridadSobreCuentas.VerificarConcesionDeAdministradorAsync"/>, decisión
/// del 2026-10-30; Dirección CAE tampoco a sí misma) y la de
/// <see cref="RolesReservadosAlTenantDeOrigen"/>— solo se aplican si el guardado
/// <b>concede</b> el rol: conservar el que la cuenta ya tenía no es concederlo, y
/// editar el nombre de un Administrador existente no debe bloquearse. Se decide antes
/// de escribir nada.
/// </para>
///
/// <para>
/// <b>Último Administrador</b> (decisión del 2026-10-30): degradar al único Administrador
/// del Tenant se rechaza, también si es la propia cuenta de quien edita
/// (<see cref="AutoridadSobreCuentas.VerificarQueNoEsElUltimoAdministradorAsync"/>).
/// </para>
///
/// <para>
/// <b>Sesión abierta</b> (SEG-1, auditoría 2026-10-29): cambiar el rol rota el sello de
/// seguridad de la cuenta en la misma escritura (<see cref="IGestionCuentasUsuario.CambiarRolAsync"/>),
/// así que la cookie y el circuito ya abiertos dejan de valer en su próxima
/// revalidación en vez de conservar el rol anterior hasta el tope de 12 h.
/// </para>
///
/// <para>
/// <b>Cuenta destino con rol de Propiedad</b>: quien actúa en un Tenant que no es su
/// Tenant de origen no la edita en ningún sentido — ni el nombre ni el rol
/// (<see cref="CuentasConRolDePropiedad"/>). Cubre lo que la regla anterior deja
/// fuera: degradar a un Administrador no concede ningún rol reservado.
/// </para>
///
/// <para>
/// <b>Permiso sensible</b> (Codex, HO-099-01 y revisión 2026-09-12):
/// <list type="bullet">
/// <item>si el rol resultante no es Administrador, se retira siempre, lo decida
/// quien lo decida: es consecuencia de perder el rol que la política exige;</item>
/// <item>si quien edita es Administrador, se aplica lo pedido salvo que sea
/// autogestión (<see cref="AutoridadSobreCuentas.EsAutogestionDelPermisoSensible"/>);</item>
/// <item>si quien edita no es Administrador y la cuenta ya lo era, se conserva el
/// valor guardado; si la está promoviendo, nace en <c>false</c>: nadie lo concede
/// (la promoción misma ya la rechaza la regla del 2026-10-30; esto queda como
/// segunda barrera).</item>
/// </list>
/// </para>
///
/// <para>
/// La ficha conserva la versión de apertura. Se valida antes de decidir el cambio de rol
/// y bajo el exclusivo de cartera en cada intento. Identity contrasta la misma versión al
/// guardar los datos y devuelve la siguiente para cambiar el rol. Un conflicto revierte
/// la transacción completa. Ante otros fallos de Identity se informa del estado del rol.
/// </para>
/// </summary>
[AreaDelEncargo("Usuarios")]
public record EditarUsuarioCommand(
    Guid UsuarioId,
    string NombreCompleto,
    string Rol,
    Guid? CoordinadorUsuarioId,
    Guid? ClienteId,
    bool PermisoConsultarAccesoDocumentosSensibles,
    Guid Version) : ICommand;

public class EditarUsuarioCommandHandler(
    IGestionCuentasUsuario cuentas,
    ICurrentUserService currentUserService,
    ITenantActual tenantActual,
    ITransaccionDeComando transaccion,
    IAsignacionAutomaticaDePrincipal asignacionAutomatica,
    IAdministradoresDelTenant administradores,
    IBloqueoCarteraUsuario bloqueoCartera,
    IEncargoDeAdministracionActual? encargoActual = null)
    : IRequestHandler<EditarUsuarioCommand, Result>
{
    public static readonly Error RolNoCambiado = Error.Crear(
        "Usuarios.RolNoCambiado",
        "No se ha cambiado nada: su cartera cambió mientras tanto. Vuelve a intentarlo.");

    public static readonly Error AutogestionPermisoSensible = Error.Crear(
        "Usuarios.AutogestionPermisoSensible",
        "No puedes conceder ni revocar tu propio permiso de rastro de acceso a documentos sensibles. " +
        "Da de alta a otro Administrador y pídele que lo gestione.");

    public async Task<Result> Handle(EditarUsuarioCommand request, CancellationToken cancellationToken)
    {
        if (!await AutoridadSobreCuentas.PuedeGestionarCuentasAsync(currentUserService))
            return Result.Fallo(AutoridadSobreCuentas.SinAutoridad);

        if (string.IsNullOrWhiteSpace(request.NombreCompleto))
            return Result.Fallo(Error.Crear("Usuarios.NombreObligatorio", "El nombre es obligatorio."));

        if (!AutoridadSobreCuentas.RolesExistentes.Contains(request.Rol))
            return Result.Fallo(AutoridadSobreCuentas.RolDesconocido);

        if (request.Rol == AutoridadSobreCuentas.RolCliente && request.ClienteId is null)
            return Result.Fallo(AutoridadSobreCuentas.ClienteRequerido);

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

        var concedeRol = !cuenta.Roles.Contains(request.Rol);
        if (concedeRol)
        {
            var concesion = await AutoridadSobreCuentas.VerificarConcesionDeAdministradorAsync(request.Rol, currentUserService);
            if (concesion.EsFallido)
                return concesion;

            var rolAsignable = RolesReservadosAlTenantDeOrigen.Verificar(
                request.Rol, await currentUserService.ObtenerTenantOrigenIdAsync(), tenantActual.TenantId,
                await RolesReservadosAlTenantDeOrigen.ActuaConAutoridadDePropiedadAsync(encargoActual));
            if (rolAsignable.EsFallido)
                return rolAsignable;
        }

        var actorEsAdministrador = await currentUserService.ObtenerRolEfectivoAsync() == AutoridadSobreCuentas.Administrador;
        var eraAdministrador = cuenta.Roles.Contains(AutoridadSobreCuentas.Administrador);

        bool permiso;
        if (request.Rol != AutoridadSobreCuentas.Administrador)
        {
            permiso = false;
        }
        else if (actorEsAdministrador)
        {
            if (AutoridadSobreCuentas.EsAutogestionDelPermisoSensible(
                    request.UsuarioId, await currentUserService.ObtenerUsuarioActualIdAsync(), request.Rol,
                    request.PermisoConsultarAccesoDocumentosSensibles, cuenta.PermisoConsultarAccesoDocumentosSensibles))
                return Result.Fallo(AutogestionPermisoSensible);

            permiso = request.PermisoConsultarAccesoDocumentosSensibles;
        }
        else
        {
            permiso = eraAdministrador && cuenta.PermisoConsultarAccesoDocumentosSensibles;
        }

        // Primer usuario elegible (ADR-011 § 2.7, enmienda 2026-10-08, punto 4): si con el rol
        // nuevo la cuenta pasa a ser la única elegible de su Operador CAE, recibe en la misma
        // transacción las operaciones sin principal. Un cambio de rol que Identity deja a medias
        // se confirma tal cual, como antes: lo cuenta el mensaje de abajo.
        var origen = await currentUserService.ObtenerTenantOrigenIdAsync();
        var puedeSerElegible = origen is not null
            && origen == tenantActual.TenantId
            && EscaladoDePrincipalDeCartera.Niveles.Contains(request.Rol);

        // Datos y rol en una transacción, con la regla del último Administrador por delante: un
        // rechazo no deja guardados los datos calculados para el rol que no se concedió (el
        // permiso sensible revocado a quien sigue siendo Administrador).
        ResultadoCambioRol cambio = null!;
        var escrita = await transaccion.EjecutarConcesionAsync(async ct =>
        {
            if (concedeRol && request.Rol != AutoridadSobreCuentas.Administrador)
            {
                var quedaAdministrador = await AutoridadSobreCuentas.VerificarQueNoEsElUltimoAdministradorAsync(
                    request.UsuarioId, tenantActual.TenantId, administradores, ct);
                if (quedaAdministrador.EsFallido)
                    return quedaAdministrador;
            }
            else if (concedeRol && tenantActual.TenantId is { } tenantId)
            {
                // Al conceder Administrador del Tenant, el trigger de alta pedirá este mismo
                // bloqueo. Lo anticipamos como la desactivación y app_conceder_administrador_por_plataforma.
                await administradores.BloquearAsync(tenantId, ct);
            }

            // Cambiar de equipo puede recortar el ámbito efectivo del Coordinador CAE anterior
            // aun sin cambiar de rol. El exclusivo cubre ambas escrituras hasta el COMMIT. La reactivación
            // puede tomar los bloqueos en orden inverso. Cada reintento vuelve a validar la versión.
            await bloqueoCartera.BloquearExclusivoAsync(request.UsuarioId, ct);
            // Una promoción o una edición pudo confirmarse mientras esperábamos. Identity
            // recarga el sello al escribir y por sí solo no detectaría esa modificación.
            var actual = await cuentas.ObtenerAsync(request.UsuarioId, ct);
            if (actual is null || !actual.EsPropiaDelTenantActual)
                return Result.Fallo(AutoridadSobreCuentas.NoEncontrado);
            if (!VersionCuenta.Coincide(request.Version, actual.Version))
                return Result.Fallo(VersionCuenta.Modificada);

            var datos = await cuentas.ActualizarDatosAsync(request.UsuarioId, new DatosCuentaUsuario(
                request.NombreCompleto,
                request.Rol == AutoridadSobreCuentas.RolGestorCae ? request.CoordinadorUsuarioId : null,
                request.Rol == AutoridadSobreCuentas.RolCliente ? request.ClienteId : null,
                permiso), request.Version, ct);
            if (datos.EsFallido)
                return datos.Error.Codigo == AutoridadSobreCuentas.NoEncontrado.Codigo
                    ? datos
                    : Result.Fallo(Error.Crear(datos.Error.Codigo, $"No pudimos guardar los cambios. {datos.Error.Mensaje}"));

            if (!concedeRol)
                return Result.Exito();

            cambio = await cuentas.CambiarRolAsync(request.UsuarioId, request.Rol, datos.Valor, ct);
            if (cambio.Desenlace == DesenlaceCambioRol.CuentaModificada)
                return Result.Fallo(VersionCuenta.Modificada);
            if (cambio.Desenlace != DesenlaceCambioRol.Cambiado || !puedeSerElegible)
                return Result.Exito();

            return await asignacionAutomatica.AlPrimerElegibleAsync(request.UsuarioId, origen!.Value, ct)
                ? Result.Exito()
                : Result.Fallo(RolNoCambiado);
        }, cancellationToken);
        if (escrita.EsFallido || !concedeRol)
            return escrita;

        return cambio.Desenlace switch
        {
            DesenlaceCambioRol.Cambiado => Result.Exito(),
            DesenlaceCambioRol.NoEncontrada => Result.Fallo(AutoridadSobreCuentas.NoEncontrado),
            DesenlaceCambioRol.FalloAlQuitarConservaElAnterior => Result.Fallo(Error.Crear(
                "Usuarios.RolConservado",
                $"Los datos se guardaron, pero no pudimos cambiar el rol. {cambio.MotivoIdentity} El usuario conserva su rol anterior.")),
            _ => Result.Fallo(Error.Crear(
                "Usuarios.SinRol",
                $"Los datos se guardaron, pero el cambio de rol quedó a medias. {cambio.MotivoIdentity} " +
                "El usuario se quedó sin ningún rol asignado: revísalo y asígnaselo a mano.")),
        };
    }
}
