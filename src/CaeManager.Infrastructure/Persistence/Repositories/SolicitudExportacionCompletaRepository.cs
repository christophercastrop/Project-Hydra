using CaeManager.Domain.Auditoria;
using CaeManager.Domain.Exportacion;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Infrastructure.Persistence.Repositories;

/// <inheritdoc cref="ISolicitudExportacionCompletaRepository"/>
public class SolicitudExportacionCompletaRepository(CaeManagerDbContext dbContext) : ISolicitudExportacionCompletaRepository
{
    // Sin filtro de estado: también cuentan las fallidas (D-8, OWASP API4:2023).
    public Task<bool> ExisteRegistradaDesdeAsync(DateTime desdeUtc, CancellationToken cancellationToken = default) =>
        dbContext.SolicitudesExportacionCompleta.AnyAsync(s => s.SolicitadaEnUtc > desdeUtc, cancellationToken);

    public Task<bool> ExisteSinFinalizarAsync(CancellationToken cancellationToken = default) =>
        dbContext.SolicitudesExportacionCompleta.AnyAsync(s => s.Estado == EstadoSolicitudExportacionCompleta.Pendiente
            || s.Estado == EstadoSolicitudExportacionCompleta.EnCurso, cancellationToken);

    public async Task<IReadOnlyList<SolicitudExportacionCompleta>> ListarActualesAsync(CancellationToken cancellationToken = default)
    {
        // El servicio de fondo opera en otro contexto. No reutilizar la instancia pendiente del circuito.
        var solicitudes = dbContext.SolicitudesExportacionCompleta.AsNoTracking();
        var ultima = solicitudes.OrderByDescending(s => s.SolicitadaEnUtc).Select(s => s.Id).Take(1);
        return await solicitudes.Where(s => ultima.Contains(s.Id) || s.Estado == EstadoSolicitudExportacionCompleta.Lista)
            .OrderByDescending(s => s.SolicitadaEnUtc).ToListAsync(cancellationToken);
    }

    public Task<SolicitudExportacionCompleta?> ObtenerPorIdAsync(Guid id, CancellationToken cancellationToken = default) =>
        dbContext.SolicitudesExportacionCompleta.AsNoTracking().SingleOrDefaultAsync(s => s.Id == id, cancellationToken);

    public void Agregar(SolicitudExportacionCompleta solicitud) => dbContext.SolicitudesExportacionCompleta.Add(solicitud);

    public void AgregarAuditoria(RegistroAuditoria registro) => dbContext.RegistrosAuditoria.Add(registro);

    public async Task GuardarResultadoTransferenciaAsync(RegistroAuditoria registro, CancellationToken cancellationToken)
    {
        if (dbContext.ChangeTracker.HasChanges() || dbContext.Database.CurrentTransaction is not null)
            throw new InvalidOperationException("El resultado de la transferencia requiere un guardado independiente.");

        var entrada = dbContext.RegistrosAuditoria.Add(registro);
        try
        {
            await dbContext.SaveChangesAsync(cancellationToken);
        }
        finally
        {
            // Si falla, ningún guardado posterior del circuito debe arrastrar esta evidencia.
            entrada.State = EntityState.Detached;
        }
    }
}
