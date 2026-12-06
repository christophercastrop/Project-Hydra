using CaeManager.Domain.Blindaje42;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Infrastructure.Persistence.Repositories;

public class SolicitudCertificacionTgssRepository(CaeManagerDbContext dbContext) : ISolicitudCertificacionTgssRepository
{
    // El filtro global de Empresas excluye las bajas lógicas también para usuarios con acceso total.
    public Task<SolicitudCertificacionTgss?> ObtenerPorIdAsync(Guid id, CancellationToken cancellationToken = default) =>
        dbContext.SolicitudesCertificacionTgss.FirstOrDefaultAsync(
            s => s.Id == id && dbContext.Empresas.Any(e => e.Id == s.EmpresaId), cancellationToken);

    public void Agregar(SolicitudCertificacionTgss solicitud) =>
        dbContext.SolicitudesCertificacionTgss.Add(solicitud);
}
