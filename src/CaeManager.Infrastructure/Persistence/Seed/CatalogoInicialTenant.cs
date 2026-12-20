using CaeManager.Application.Tenants;

namespace CaeManager.Infrastructure.Persistence.Seed;

public sealed class CatalogoInicialTenant(CaeManagerDbContext dbContext) : ICatalogoInicialTenant
{
    public void AgregarAlTenantActivo() =>
        dbContext.TiposDocumento.AddRange(TipoDocumentoSeedData.CrearCopiasSinTiposDeSaludSalvoAptitud());
}
