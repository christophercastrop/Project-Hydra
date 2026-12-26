using CaeManager.Domain.Comunicaciones;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Infrastructure.Persistence.Repositories;

public class SugerenciaVisitaCorreoRepository(CaeManagerDbContext dbContext) : ISugerenciaVisitaCorreoRepository
{
    public Task<SugerenciaVisitaCorreo?> ObtenerPorIdAsync(Guid id, CancellationToken cancellationToken = default) =>
        dbContext.SugerenciasVisitaCorreo.FirstOrDefaultAsync(s => s.Id == id, cancellationToken);

    public Task<bool> ExisteDelMensajeAsync(Guid mensajeId, CancellationToken cancellationToken = default) =>
        dbContext.SugerenciasVisitaCorreo.AnyAsync(s => s.MensajeId == mensajeId, cancellationToken);

    public void Agregar(SugerenciaVisitaCorreo sugerencia) => dbContext.SugerenciasVisitaCorreo.Add(sugerencia);
}
