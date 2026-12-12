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

    public async Task<bool?> VersionGuardadaAsync(Guid versionId, Guid centroId, CancellationToken cancellationToken = default)
    {
        // Una sola consulta: la fila del Centro, que existe, prueba que la conexión ve los datos del Tenant propietario; si
        // no sale (sin contexto firmado, o el Centro dado de baja entre tanto), no se puede decir que la versión no esté.
        var fila = await dbContext.Centros.AsNoTracking()
            .Where(c => c.Id == centroId)
            .Select(c => new { Guardada = dbContext.VersionesInformacionCentro.Any(v => v.Id == versionId) })
            .FirstOrDefaultAsync(cancellationToken);
        return fila?.Guardada;
    }

    public void Agregar(DocumentoInformacionCentro documento) => dbContext.DocumentosInformacionCentro.Add(documento);
}
