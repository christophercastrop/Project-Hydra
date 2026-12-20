using CaeManager.Application.Common;
using CaeManager.Application.Tenants;

namespace CaeManager.Application.Tests.Tenants;

/// <summary>Apunta con qué Tenant activo se pidió el catálogo inicial en cada llamada.</summary>
internal sealed class CatalogoInicialTenantFalso : ICatalogoInicialTenant
{
    public List<Guid?> TenantsActivos { get; } = [];

    public void AgregarAlTenantActivo() => TenantsActivos.Add(AmbitoTenantExplicito.TenantIdActual);
}
