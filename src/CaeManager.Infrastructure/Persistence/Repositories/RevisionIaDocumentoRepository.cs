using CaeManager.Domain.Documentos;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Infrastructure.Persistence.Repositories;

public class RevisionIaDocumentoRepository(CaeManagerDbContext dbContext) : IRevisionIaDocumentoRepository
{
    public async Task<RevisionIaDocumento?> ObtenerPorIdAsync(Guid id, CancellationToken cancellationToken = default) =>
        (await dbContext.ListarActualesAsync(dbContext.RevisionesIaDocumento, r => r.Id == id, cancellationToken)).FirstOrDefault();

    public void Agregar(RevisionIaDocumento revision) => dbContext.RevisionesIaDocumento.Add(revision);
}
