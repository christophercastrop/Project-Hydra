using CaeManager.Domain.DerechosInteresado;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Infrastructure.Persistence.Repositories;

public class SolicitudDerechoInteresadoRepository(CaeManagerDbContext dbContext) : ISolicitudDerechoInteresadoRepository
{
    public Task<SolicitudDerechoInteresado?> ObtenerPorIdAsync(Guid id, CancellationToken cancellationToken) =>
        dbContext.ObtenerActualAsync(dbContext.SolicitudesDerechoInteresado.Where(s => s.Id == id), cancellationToken);

    public async Task<PaginaSolicitudesDerecho> ListarAsync(int pagina, CancellationToken cancellationToken)
    {
        var solicitudes = dbContext.SolicitudesDerechoInteresado.AsNoTracking();
        var total = await solicitudes.CountAsync(cancellationToken);
        pagina = Math.Clamp(pagina, 1, PaginaSolicitudesDerecho.CalcularPaginas(total));
        var filas = await solicitudes
            .OrderBy(s => s.PlazoVencimiento)
            .ThenBy(s => s.RegistradaEnUtc)
            .ThenBy(s => s.Id)
            .Skip((pagina - 1) * PaginaSolicitudesDerecho.Tamano)
            .Take(PaginaSolicitudesDerecho.Tamano)
            .Select(s => new FilaSolicitudDerecho(s.Id, s.Tipo, s.NombreInteresado, s.Estado, s.PlazoVencimiento))
            .ToListAsync(cancellationToken);
        return new PaginaSolicitudesDerecho(filas, pagina, total);
    }

    public async Task<IReadOnlyList<DateOnly>> PlazosAbiertosHastaAsync(DateOnly hasta, CancellationToken cancellationToken) =>
        await dbContext.SolicitudesDerechoInteresado
            .Where(s => s.PlazoVencimiento <= hasta &&
                (s.Estado == EstadoSolicitudDerecho.Recibida ||
                 s.Estado == EstadoSolicitudDerecho.IdentidadVerificada ||
                 s.Estado == EstadoSolicitudDerecho.EnCurso))
            .Select(s => s.PlazoVencimiento)
            .ToListAsync(cancellationToken);

    public void Agregar(SolicitudDerechoInteresado solicitud) => dbContext.SolicitudesDerechoInteresado.Add(solicitud);
}
