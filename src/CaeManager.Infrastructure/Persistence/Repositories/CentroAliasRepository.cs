using CaeManager.Domain.Centros;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Infrastructure.Persistence.Repositories;

public class CentroAliasRepository(CaeManagerDbContext dbContext) : ICentroAliasRepository
{
    public async Task<IReadOnlyList<CentroAlias>> ListarPorCentroAsync(Guid centroId, CancellationToken cancellationToken = default) =>
        await dbContext.CentrosAlias.Where(a => a.CentroId == centroId).ToListAsync(cancellationToken);

    public void Agregar(CentroAlias alias) => dbContext.CentrosAlias.Add(alias);

    public void Quitar(CentroAlias alias) => dbContext.CentrosAlias.Remove(alias);
}
