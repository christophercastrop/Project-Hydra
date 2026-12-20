using CaeManager.Infrastructure.Persistence;

namespace CaeManager.Infrastructure.Exportacion;

internal interface ILecturaExportacionTenant
{
    Type Entidad { get; }
    IAsyncEnumerable<object> Leer(CaeManagerDbContext contexto, Guid tenantId);
}
