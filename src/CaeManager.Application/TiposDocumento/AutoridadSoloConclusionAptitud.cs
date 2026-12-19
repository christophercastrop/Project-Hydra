using CaeManager.Application.Common;
using CaeManager.Application.Plataforma;
using CaeManager.Application.Tenants;
using CaeManager.Domain.Common;

namespace CaeManager.Application.TiposDocumento;

/// <summary>
/// Quién pone y quita la marca «solo conclusión de aptitud» de un tipo de documento. En el Tenant propietario de la
/// Empresa contratista la marca abre la lectura entre Tenants de los Documentos de salud de ese tipo, así que rige el
/// mismo criterio que para dar o retirar esa lectura (B9-2, Chris, 2026-12-03): un Administrador con cuenta en el propio
/// Tenant, leído en la base. No basta el rol efectivo Administrador: ni el Administrador de un Operador CAE externo que
/// entra por Asignación de Operación, ni quien administra por Encargo, tampoco con encargo pleno, porque su cuenta es de
/// otro Tenant. Tampoco un Actor de Plataforma TALVEG en Sesión Privilegiada, revalidada en la base, ni nadie que actúe
/// como un Usuario simulado.
///
/// <para>
/// El Tenant es siempre el actual, nunca un parámetro, y falla cerrado si falta cualquier dato. El criterio se repite aquí,
/// y no se llama a <c>AutorizacionLecturaAutoridad</c>, porque el catálogo de tipos es del Núcleo y no puede depender de
/// Inbound (ADR-013). El Command está además fuera del Encargo no pleno
/// (<see cref="Tenants.Encargo.ActosExcluidosDelEncargo"/>).
/// </para>
/// </summary>
public static class AutoridadSoloConclusionAptitud
{
    public static readonly Error SoloAdministradorConCuentaPropia = Error.Crear(
        "TipoDocumento.SoloConclusionSoloAdministradorConCuentaPropia",
        "Solo un Administrador con cuenta en esta organización puede cambiar esta marca.");

    public static async Task<bool> PuedeCambiarAsync(
        ISesionPrivilegiadaActual sesionPrivilegiada,
        IActorAuditoria actorAuditoria,
        ITenantActual tenantActual,
        ICurrentUserService currentUserService,
        IAdministradorDelTenantPropietario administradorDelTenant,
        CancellationToken cancellationToken) =>
        tenantActual.TenantId is { } tenantId
        && await sesionPrivilegiada.RevalidarAsync(cancellationToken) is null
        && (await actorAuditoria.ObtenerAsync()).UsuarioSimuladoId is null
        && await currentUserService.ObtenerTenantOrigenIdAsync() == tenantId
        && await currentUserService.ObtenerUsuarioActualIdAsync() is { } usuarioId
        && await administradorDelTenant.EsAdministradorEnBaseAsync(usuarioId, tenantId, cancellationToken);
}
