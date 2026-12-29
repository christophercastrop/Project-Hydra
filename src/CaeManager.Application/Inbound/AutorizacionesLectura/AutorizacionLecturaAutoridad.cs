using CaeManager.Application.Common;
using CaeManager.Application.Tenants;
using CaeManager.Domain.Common;

namespace CaeManager.Application.Inbound.AutorizacionesLectura;

/// <summary>
/// Quién consulta las autorizaciones de lectura documental del Tenant de la Empresa contratista y
/// quién da, revoca y restablece el consentimiento único de lectura (B-09b).
///
/// <para>
/// <b>Leer: rol efectivo Administrador en el Tenant activo</b> (<see cref="EsAdministradorAsync"/>), y falla cerrado.
/// Antes, los handlers pasan por la capacidad ParticipanteTec de <c>IAutorizacionInbound</c> (B-03), que aplica DN-2: el
/// Administrador del Tenant TEC, en su propio Tenant o como Operador CAE externo que lo opera en Outbound, nunca con
/// papel Inbound ni sin papel. El rol efectivo Administrador incluye también a quien administra por encargo pleno y al
/// Administrador de un Operador CAE externo con Asignación de Operación, porque su perfil de origen rige en el Workspace
/// operativo derivado con todos sus poderes (decisión del 2026-10-20, más amplia que la del encargo de administración
/// pleno del 2026-10-15). Con encargo no pleno, el área entera queda fuera (<c>ActosExcluidosDelEncargo.AreasExcluidas</c>).
/// Gestor CAE, Coordinador CAE, Dirección CAE, Consulta y Cliente quedan fuera aunque su rol escriba.
/// </para>
///
/// <para>
/// <b>Dar, revocar o restablecer la lectura: además, una cuenta Administrador del propio Tenant TEC</b>
/// (<see cref="EsAdministradorConCuentaPropiaAsync"/>; decisión de Chris del 2026-12-03, B9-2). Ni el Administrador de un
/// Operador CAE externo que opera el Tenant por Asignación de Operación, ni quien lo administra por encargo, ni con
/// encargo pleno: su rol efectivo es Administrador, pero su cuenta es de otro Tenant. Vale para los cuatro comandos del
/// consentimiento. Es el mismo predicado
/// que la base aplica a <c>app_inbound_tec_decidir_contrato</c> con <c>app_es_administrador_del_tenant</c>: pertenencia
/// de la cuenta al Tenant y rol Administrador, leídos en la base, con la cuenta activa.
/// </para>
///
/// <para>
/// <b>Una Sesión Privilegiada de plataforma nunca concede.</b> Bajo el plano 3 el rol efectivo es null, así que este
/// predicado ya la rechaza; y antes, <c>AutorizacionEscrituraBehavior</c> deniega todo comando que no sea
/// <c>IComandoDeAprovisionamiento</c>, y estos no lo son. Soporte TALVEG no es Administrador del Tenant.
/// </para>
/// </summary>
public static class AutorizacionLecturaAutoridad
{
    // Application no puede referenciar Infrastructure.Identity.Roles: mismo motivo que en AutorizacionEscrituraBehavior.
    private const string RolAdministrador = "Administrador";

    public static readonly Error SoloAdministrador = Error.Crear(
        "AutorizacionLectura.SoloAdministrador",
        "Solo el Administrador de la organización puede autorizar la lectura de sus documentos.");

    /// <summary>Un único error aunque falte más de un Trabajador: no dice cuál ni cuántos existen.</summary>
    public static readonly Error TrabajadorNoEncontrado = Error.Crear(
        "AutorizacionLectura.TrabajadorNoEncontrado", "No encontramos alguno de los Trabajadores seleccionados.");

    /// <summary>
    /// Rol efectivo Administrador, pero la cuenta no es Administrador del propio Tenant TEC: el Administrador de un Operador
    /// CAE externo que opera el Tenant por Asignación de Operación o por encargo (B9-2). Distinto de
    /// <see cref="SoloAdministrador"/> para que quien sí es Administrador sepa por qué no puede.
    /// </summary>
    public static readonly Error SoloAdministradorConCuentaPropia = Error.Crear(
        "AutorizacionLectura.SoloAdministradorConCuentaPropia",
        "Solo un Administrador con cuenta en esta organización puede autorizar o retirar la lectura de sus documentos.");

    public static async Task<bool> EsAdministradorAsync(ICurrentUserService currentUserService) =>
        await currentUserService.ObtenerRolEfectivoAsync() == RolAdministrador;

    /// <summary>
    /// En los actos del Tenant TEC que admiten operación Outbound, comprueba la cuenta activa en su
    /// Tenant de origen. Se exige además de ParticipanteTec y del rol efectivo de la sesión.
    /// No sustituye a la cuenta propia exigida para decidir el consentimiento.
    /// </summary>
    internal static async Task<bool> SigueSiendoAdministradorAsync(
        ICurrentUserService usuario, IAdministradorDelTenantPropietario cuentas,
        Guid actor, Guid origen, CancellationToken ct) =>
        actor != Guid.Empty && origen != Guid.Empty
        && await usuario.ObtenerUsuarioActualIdAsync() == actor
        && await usuario.ObtenerTenantOrigenIdAsync() == origen
        && await EsAdministradorAsync(usuario)
        && await cuentas.EsAdministradorEnBaseAsync(actor, origen, ct);

    /// <summary>
    /// Si quien actúa es una cuenta Administrador del propio Tenant activo (B9-2, Chris, 2026-12-03). Se exige además de
    /// <see cref="EsAdministradorAsync"/>, nunca en su lugar. Tres condiciones, todas necesarias, y falla cerrado si falta
    /// cualquier dato:
    /// <list type="bullet">
    /// <item>El Tenant de origen de la sesión es el Tenant activo: en un Workspace operativo derivado, por Asignación de
    /// Operación o por encargo, la cuenta es de otro Tenant y aquí ya no pasa.</item>
    /// <item>Hay usuario resuelto.</item>
    /// <item>Esa cuenta pertenece al Tenant activo, está activa y tiene el rol Administrador, leído en la base
    /// (<see cref="IAdministradorDelTenantPropietario"/>), no en la claim: una cuenta degradada o desactivada con la sesión
    /// abierta no decide. Es el predicado de <c>app_es_administrador_del_tenant</c>, que exige la función de decidir el
    /// contrato del Tenant TEC.</item>
    /// </list>
    /// No lee el rol de origen de Identity de la sesión (<see cref="ICurrentUserService.ObtenerRolOrigenAsync"/>): el puerto
    /// pregunta por la pertenencia y el rol en el Tenant activo, como en el resto de actos del plano de Propiedad.
    /// </summary>
    public static async Task<bool> EsAdministradorConCuentaPropiaAsync(
        ICurrentUserService currentUserService,
        ITenantActual tenantActual,
        IAdministradorDelTenantPropietario administradorDelTenant,
        CancellationToken cancellationToken) =>
        tenantActual.TenantId is { } tenantId
        && await currentUserService.ObtenerTenantOrigenIdAsync() == tenantId
        && await currentUserService.ObtenerUsuarioActualIdAsync() is { } usuarioId
        && await administradorDelTenant.EsAdministradorEnBaseAsync(usuarioId, tenantId, cancellationToken);
}
