using CaeManager.Domain.Inbound.InformacionCentro;
using CaeManager.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Infrastructure.Inbound.Persistence;

/// <inheritdoc cref="IDocumentoInformacionCentroRepository" />
public class DocumentoInformacionCentroRepository(CaeManagerDbContext dbContext) : IDocumentoInformacionCentroRepository
{
    public Task<DocumentoInformacionCentro?> ObtenerConVersionesAsync(Guid id, CancellationToken cancellationToken = default) =>
        dbContext.DocumentosInformacionCentro
            .Include(d => d.Versiones)
            .FirstOrDefaultAsync(d => d.Id == id && !d.EstaEliminado, cancellationToken);

    public void Agregar(DocumentoInformacionCentro documento) => dbContext.DocumentosInformacionCentro.Add(documento);
}
