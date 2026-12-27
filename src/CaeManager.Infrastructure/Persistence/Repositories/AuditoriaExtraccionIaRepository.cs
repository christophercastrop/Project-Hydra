using CaeManager.Domain.DocumentosIa;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Infrastructure.Persistence.Repositories;

public class AuditoriaExtraccionIaRepository(CaeManagerDbContext dbContext) : IAuditoriaExtraccionIaRepository
{
    public void Agregar(AuditoriaExtraccionIa auditoria) => dbContext.AuditoriasExtraccionIa.Add(auditoria);

    public Task<AuditoriaExtraccionIa?> ObtenerPorIdAsync(Guid id, CancellationToken cancellationToken = default) =>
        dbContext.AuditoriasExtraccionIa.FirstOrDefaultAsync(a => a.Id == id, cancellationToken);
}
