using CaeManager.Application.Common;

namespace CaeManager.Application.Tests;

/// <summary>Tenant fijo. Sin argumento, el de una entidad a la que ningún guardado ha sellado su Tenant propietario.</summary>
public class TenantActualFijoFalso(Guid tenantId = default) : ITenantActual
{
    public Guid? TenantId => tenantId;
}
