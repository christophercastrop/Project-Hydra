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
            dbContext.LineasWhatsApp.Include(l => l.MiembrosPool), l => l.Id == id, cancellationToken)).FirstOrDefault();
        // La relectura de la línea no repone su grupo: reemplazarlo intentaría borrar a un miembro que otra persona ya quitó.
        if (linea is not null)
            await dbContext.RecargarColeccionAsync(linea, l => l.MiembrosPool, cancellationToken);
        return linea;
    }

    public Task<LineaWhatsApp?> ObtenerPorConexionAsync(Guid conexionIntegracionId, CancellationToken cancellationToken = default) =>
        dbContext.LineasWhatsApp
            .Include(l => l.MiembrosPool)
            .FirstOrDefaultAsync(l => l.ConexionIntegracionId == conexionIntegracionId, cancellationToken);

    public void Agregar(LineaWhatsApp linea) => dbContext.LineasWhatsApp.Add(linea);
}
