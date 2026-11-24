using CaeManager.Application.Common;
using CaeManager.Application.Inbound.ContratosAcceso;
using CaeManager.Application.Tests.Integraciones;
using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.ContratosAcceso;

namespace CaeManager.Application.Tests.Inbound.ContratosAcceso;

public class ContratoAccesoRepositorioFalso : IContratoAccesoRepository
{
    public List<ContratoAcceso> Contratos { get; } = [];

    public Task<ContratoAcceso?> ObtenerPorIdAsync(Guid id, CancellationToken cancellationToken = default) =>
        Task.FromResult(Contratos.FirstOrDefault(c => c.Id == id && !c.EstaEliminado));

    public void Agregar(ContratoAcceso contrato) => Contratos.Add(contrato);
}

public class ContratosAccesoQueryContextFalso : IContratosAccesoQueryContext
{
    public List<ContratoAcceso> ListaContratos { get; } = [];

    // El filtro global de soft delete lo pone el DbContext real; el doble lo reproduce para que las consultas se
    // prueben contra lo mismo que verían.
    public IQueryable<ContratoAcceso> ContratosAcceso =>
        new TestAsyncQueryable<ContratoAcceso>(ListaContratos.Where(c => !c.EstaEliminado).AsQueryable());
}

public sealed class PoliticaNotaInternaFalsa(bool puedeLeer) : IPoliticaNotaInterna
{
    public Task<bool> PuedeLeerAsync(CancellationToken cancellationToken = default) => Task.FromResult(puedeLeer);

    public Task<bool> TieneAccesoTotalAlTenantAsync(CancellationToken cancellationToken = default) => Task.FromResult(false);
}

/// <summary>El Tenant de la sesión; <c>null</c> = sin Tenant resuelto.</summary>
public sealed class TenantActualFijo(Guid? tenantId) : ITenantActual
{
    public Guid? TenantId => tenantId;
}

public static class TenantDeEntidad
{
    /// <summary>Lo que estampa el interceptor de sellado al guardar: el doble no lo hace.</summary>
    public static T Fijar<T>(T entidad, Guid tenantId) where T : EntidadConTenant
    {
        typeof(EntidadConTenant).GetProperty(nameof(EntidadConTenant.TenantId))!.SetValue(entidad, tenantId);
        return entidad;
    }
}
