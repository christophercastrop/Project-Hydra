using CaeManager.Application.Common;

namespace CaeManager.IntegrationTests.Tenants;

internal sealed class TenantActualDeAlta : ITenantActual
{
    public Guid? TenantDeSesion { get; set; }
    public Guid? TenantId => AmbitoTenantExplicito.TenantIdActual ?? TenantDeSesion;
}
