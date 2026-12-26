using CaeManager.Domain.Comunicaciones;
using CaeManager.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Infrastructure.Persistence.Repositories;

public class ClasificacionRelevanciaCaeRepository(CaeManagerDbContext dbContext) : IClasificacionRelevanciaCaeRepository
{
    public void Agregar(ClasificacionRelevanciaCae clasificacion) => dbContext.ClasificacionesRelevanciaCae.Add(clasificacion);

    /// <summary>También la añadida en esta unidad de trabajo: un aviso puede traer varios correos de una conversación antes de guardar.</summary>
    public async Task<ClasificacionRelevanciaCae?> ObtenerPorConversacionIdAsync(Guid conversacionId, CancellationToken cancellationToken = default) =>
        dbContext.ClasificacionesRelevanciaCae.Local.FirstOrDefault(c => c.ConversacionId == conversacionId)
        ?? await dbContext.ClasificacionesRelevanciaCae.FirstOrDefaultAsync(c => c.ConversacionId == conversacionId, cancellationToken);
}
