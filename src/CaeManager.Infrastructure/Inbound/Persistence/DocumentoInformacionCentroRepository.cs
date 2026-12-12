using CaeManager.Domain.Inbound.InformacionCentro;
using CaeManager.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Infrastructure.Inbound.Persistence;

/// <inheritdoc cref="IDocumentoInformacionCentroRepository" />
public class DocumentoInformacionCentroRepository(CaeManagerDbContext dbContext) : IDocumentoInformacionCentroRepository
{
    public async Task<DocumentoInformacionCentro?> ObtenerConVersionesAsync(Guid id, CancellationToken cancellationToken = default)
    {
        // EF no reemplaza los valores de una instancia ya rastreada al materializar otra consulta: el documento se relee
        // (ObtenerActualAsync) y, si el circuito ya tenía alguna de sus versiones, la colección también, para que la vigente
        // de antes de otra publicación no siga publicada junto a la nueva. Sin nada rastreado, la consulta ya es la base.
        var yaRastreado = dbContext.ChangeTracker.Entries<DocumentoInformacionCentro>().Any(e => e.Entity.Id == id)
                          || dbContext.ChangeTracker.Entries<VersionInformacionCentro>().Any(e => e.Entity.DocumentoId == id);
        var documento = await dbContext.ObtenerActualAsync(
            dbContext.DocumentosInformacionCentro.Include(d => d.Versiones).Where(d => d.Id == id && !d.EstaEliminado),
            cancellationToken);
        if (documento is not null && yaRastreado)
            await dbContext.RecargarColeccionAsync(documento, d => d.Versiones, cancellationToken);
        return documento;
    }

    public Task<bool> VersionGuardadaAsync(Guid versionId, CancellationToken cancellationToken = default) =>
        dbContext.VersionesInformacionCentro.AsNoTracking().AnyAsync(v => v.Id == versionId, cancellationToken);

    public void Agregar(DocumentoInformacionCentro documento) => dbContext.DocumentosInformacionCentro.Add(documento);
}
