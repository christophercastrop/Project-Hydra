using CaeManager.Domain.Inbound.ConsentimientoLectura;
using CaeManager.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Infrastructure.Inbound.Persistence;

/// <summary>
/// Sin <c>Eliminar</c>: el consentimiento se revoca y la revocación se restablece, una vez cada uno; el rol de runtime no
/// tiene DELETE sobre sus tablas y los disparadores de B-09a impiden reabrir una fila cerrada. Los índices únicos
/// filtrados (un consentimiento sin revocar por Tenant, una revocación vigente por par) cierran la carrera entre dos
/// altas simultáneas que la comprobación previa de los handlers no ve.
/// </summary>
public class ConsentimientoLecturaRepository(CaeManagerDbContext dbContext) : IConsentimientoLecturaRepository
{
    public Task<ConsentimientoLecturaDocumental?> ObtenerConsentimientoSinRevocarAsync(CancellationToken cancellationToken = default) =>
        dbContext.ConsentimientosLecturaDocumental.FirstOrDefaultAsync(c => c.RevocadoEnUtc == null, cancellationToken);

    public Task<ConsentimientoLecturaDocumental?> ObtenerConsentimientoAsync(Guid consentimientoId, CancellationToken cancellationToken = default) =>
        dbContext.ConsentimientosLecturaDocumental.FirstOrDefaultAsync(c => c.Id == consentimientoId, cancellationToken);

    public void AgregarConsentimiento(ConsentimientoLecturaDocumental consentimiento) =>
        dbContext.ConsentimientosLecturaDocumental.Add(consentimiento);

    public Task<RevocacionLecturaTenantTce?> ObtenerRevocacionVigenteAsync(Guid tenantTceId, CancellationToken cancellationToken = default) =>
        dbContext.RevocacionesLecturaTenantTce.FirstOrDefaultAsync(
            r => r.TenantTceId == tenantTceId && r.RestablecidaEnUtc == null, cancellationToken);

    public Task<RevocacionLecturaTenantTce?> ObtenerRevocacionAsync(Guid revocacionId, CancellationToken cancellationToken = default) =>
        dbContext.RevocacionesLecturaTenantTce.FirstOrDefaultAsync(r => r.Id == revocacionId, cancellationToken);

    public void AgregarRevocacion(RevocacionLecturaTenantTce revocacion) => dbContext.RevocacionesLecturaTenantTce.Add(revocacion);

    public async Task<bool> TieneRelacionPropiaConTenantTceAsync(Guid tenantTceId, CancellationToken cancellationToken = default) =>
        await dbContext.ConfirmacionesTenantTce.AnyAsync(c => c.TenantTceId == tenantTceId, cancellationToken)
        || await dbContext.AsignacionesTrabajadorContratoAcceso.AnyAsync(a => a.TenantTceId == tenantTceId, cancellationToken);
}
