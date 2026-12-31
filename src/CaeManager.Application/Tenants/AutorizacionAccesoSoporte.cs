using CaeManager.Application.Common;
using CaeManager.Domain.Common;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Tenants;

/// <summary>
/// Único punto de verdad de si el tenant de ORIGEN del usuario actual es la
/// organización marcada <c>Tenant.EsPlataforma</c> — la mitad del criterio que
/// <c>AbrirAccesoSoporteCommand</c> y <c>CerrarAccesoSoporteCommand</c>
/// comprueban antes de dejar tocar la ventana de un acceso de soporte (la otra
/// mitad, que el tenant de origen sea además la Consultora de esa delegación
/// concreta, ya la expone <c>DelegacionDto.SomosLaConsultora</c> — no hace
/// falta repetirla aquí).
///
/// <para>
/// Se extrae para que <c>EsTenantOrigenPlataformaQuery</c> pueda ofrecérselo a
/// la vista sin reimplementar la consulta: mismo <see cref="ITenantsQueryContext"/>,
/// mismo campo, ninguna copia. Deliberadamente nombrada sin el término
/// "Delegacion": no hace falta para este predicado, y evitarlo mantiene sin
/// tocar el trinquete de <c>TerminologiaCanonicaTests</c> (§ 5 del contrato).
/// </para>
/// </summary>
internal static class AutorizacionAccesoSoporte
{
    /// <summary>Se envió el COMMIT y no se pudo saber si llegó: ni se da por hecho ni se dice que no se guardó.</summary>
    internal static readonly Error ConfirmacionIncierta = Error.Crear(
        "Soporte.ConfirmacionIncierta",
        "No pudimos confirmar si el cambio se guardó. Recarga la página y comprueba el estado del acceso antes de repetirlo.");

    internal static async Task<bool> EsTenantOrigenPlataformaAsync(
        Guid? tenantOrigenId, ITenantsQueryContext dbContext, CancellationToken cancellationToken) =>
        tenantOrigenId is { } id && await EsOrganizacionDePlataformaAsync(id, dbContext, cancellationToken);

    internal static Task<bool> EsOrganizacionDePlataformaAsync(
        Guid tenantId, ITenantsQueryContext dbContext, CancellationToken cancellationToken) =>
        dbContext.Tenants.AnyAsync(t => t.Id == tenantId && t.EsPlataforma, cancellationToken);
}
