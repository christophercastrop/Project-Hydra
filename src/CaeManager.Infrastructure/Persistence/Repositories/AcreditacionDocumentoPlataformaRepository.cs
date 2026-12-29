using CaeManager.Domain.Documentos;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Infrastructure.Persistence.Repositories;

public class AcreditacionDocumentoPlataformaRepository(CaeManagerDbContext dbContext) : IAcreditacionDocumentoPlataformaRepository
{
    public Task BloquearEnvioDeVersionSustituidaAsync(Guid tenantId, Guid acreditacionId, CancellationToken cancellationToken)
    {
        if (dbContext.Database.CurrentTransaction is null)
            throw new InvalidOperationException("La anotación del envío exige una transacción.");

        return CandadoTransaccionalDeTenant.TomarAsync(
            dbContext, $"app.envio_sustituido:{tenantId:N}:{acreditacionId:N}", cancellationToken);
    }

    public Task<AcreditacionDocumentoPlataforma?> ObtenerPorIdAsync(Guid id, CancellationToken cancellationToken = default) =>
        dbContext.AcreditacionesDocumentoPlataforma
            .Include(a => a.HistorialRechazos)
            .Include(a => a.CambiosEstado)
            .AsSplitQuery()
            .FirstOrDefaultAsync(a => a.Id == id, cancellationToken);

    public async Task<AcreditacionDocumentoPlataforma?> ObtenerPorIdActualizadoAsync(Guid id, CancellationToken cancellationToken = default)
    {
        var acreditacion = await ObtenerPorIdAsync(id, cancellationToken);
        if (acreditacion is not null)
        {
            // Una consulta no refresca una entidad ya rastreada: sin esto se devolvería la copia vieja.
            var entrada = dbContext.Entry(acreditacion);
            await entrada.ReloadAsync(cancellationToken);
            await entrada.Collection(a => a.HistorialRechazos).LoadAsync(cancellationToken);
            await entrada.Collection(a => a.CambiosEstado).LoadAsync(cancellationToken);
        }

        return acreditacion;
    }

    public async Task<IReadOnlyList<AcreditacionDocumentoPlataforma>> ObtenerPorDocumentoIdAsync(Guid documentoId, CancellationToken cancellationToken = default) =>
        await dbContext.AcreditacionesDocumentoPlataforma
            .Where(a => a.DocumentoId == documentoId)
            .ToListAsync(cancellationToken);

    public async Task<IReadOnlyList<AcreditacionDocumentoPlataforma>> ObtenerPorDocumentoIdActualizadasAsync(Guid documentoId, CancellationToken cancellationToken = default) =>
        await dbContext.ListarActualesAsync(dbContext.AcreditacionesDocumentoPlataforma, a => a.DocumentoId == documentoId, cancellationToken);

    public async Task<IReadOnlyList<AcreditacionDocumentoPlataforma>> ObtenerVigentesPorCanalActualizadasAsync(Guid canalGestionDocumentalId, CancellationToken cancellationToken = default)
    {
        // Dos lecturas: el filtro de ListarActualesAsync también se evalúa en memoria y no puede consultar otra tabla.
        var delCanal = await dbContext.ListarActualesAsync(
            dbContext.AcreditacionesDocumentoPlataforma,
            a => a.CanalGestionDocumentalId == canalGestionDocumentalId, cancellationToken);
        var documentoIds = delCanal.Select(a => a.DocumentoId).ToList();
        var sustituidos = await dbContext.Documentos
            .Where(d => documentoIds.Contains(d.Id) && d.SustituidoEnUtc != null)
            .Select(d => d.Id)
            .ToListAsync(cancellationToken);
        return delCanal.Where(a => !sustituidos.Contains(a.DocumentoId)).ToList();
    }

    public IReadOnlyList<AcreditacionDocumentoPlataforma> AgregadasSinGuardar(Guid documentoId) =>
        dbContext.ChangeTracker.Entries<AcreditacionDocumentoPlataforma>()
            .Where(e => e.State == EntityState.Added && e.Entity.DocumentoId == documentoId)
            .Select(e => e.Entity)
            .ToList();

    public void Agregar(AcreditacionDocumentoPlataforma acreditacion) => dbContext.AcreditacionesDocumentoPlataforma.Add(acreditacion);
}
