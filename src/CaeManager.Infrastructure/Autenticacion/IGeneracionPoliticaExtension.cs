namespace CaeManager.Infrastructure.Autenticacion;

/// <summary>
/// La generación vigente de la política de la extensión de un Tenant propietario
/// (<c>ParametroSistema.GeneracionPoliticaExtension</c>, decisión del 2026-11-16, #2294). La credencial de la extensión
/// lleva la generación vigente al emitirse y solo vale mientras coincida con esta.
///
/// <para>
/// Quien llama pasa siempre el Tenant propietario de la cuenta de la credencial, nunca el de la petición, el de un
/// Tenant visitado ni el de una Sesión Privilegiada: la generación es del Tenant propietario de los datos de la cuenta.
/// </para>
/// </summary>
public interface IGeneracionPoliticaExtension
{
    /// <summary>
    /// La generación vigente, 0 si el Tenant no tiene fila de ajustes (rige por los valores por defecto, como en
    /// <c>TenantClaimsPrincipalFactory</c>), o <c>null</c> si no se ha podido leer. Con <c>null</c> no se emite ni se
    /// admite ninguna credencial: fallo cerrado.
    /// </summary>
    Task<int?> LeerAsync(Guid tenantPropietarioId, CancellationToken cancellationToken = default);
}
