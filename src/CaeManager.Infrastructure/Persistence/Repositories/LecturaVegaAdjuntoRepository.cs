using CaeManager.Domain.Comunicaciones;

namespace CaeManager.Infrastructure.Persistence.Repositories;

public class LecturaVegaAdjuntoRepository(CaeManagerDbContext dbContext) : ILecturaVegaAdjuntoRepository
{
    public void Agregar(LecturaVegaAdjunto lectura) => dbContext.LecturasVegaAdjunto.Add(lectura);
}
