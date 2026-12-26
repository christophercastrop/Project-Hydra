using CaeManager.Domain.Integraciones;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Infrastructure.Persistence.Repositories;

public class LineaWhatsAppRepository(CaeManagerDbContext dbContext) : ILineaWhatsAppRepository
{
    public Task<LineaWhatsApp?> ObtenerPorIdAsync(Guid id, CancellationToken cancellationToken = default) =>
        dbContext.LineasWhatsApp
            .Include(l => l.MiembrosPool)
            .FirstOrDefaultAsync(l => l.Id == id, cancellationToken);

    public async Task<LineaWhatsApp?> ObtenerActualPorIdAsync(Guid id, CancellationToken cancellationToken = default)
    {
        var linea = (await dbContext.ListarActualesAsync(
            dbContext.LineasWhatsApp, l => l.Id == id, cancellationToken)).FirstOrDefault();
        if (linea is not null)
        {
            // ReemplazarMiembrosPool solo da de alta o de baja a los miembros.
            await dbContext.ConciliarColeccionAsync(linea, l => l.MiembrosPool, recargarEscalares: false, cancellationToken);
            dbContext.Entry(linea).Collection(l => l.MiembrosPool).IsLoaded = true;
        }

        return linea;
    }

    public Task<LineaWhatsApp?> ObtenerPorConexionAsync(Guid conexionIntegracionId, CancellationToken cancellationToken = default) =>
        dbContext.LineasWhatsApp
            .Include(l => l.MiembrosPool)
            .FirstOrDefaultAsync(l => l.ConexionIntegracionId == conexionIntegracionId, cancellationToken);

    public void Agregar(LineaWhatsApp linea) => dbContext.LineasWhatsApp.Add(linea);
}
