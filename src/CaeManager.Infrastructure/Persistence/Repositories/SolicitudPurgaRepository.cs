using CaeManager.Domain.Retencion;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Infrastructure.Persistence.Repositories;

public class SolicitudPurgaRepository(CaeManagerDbContext dbContext) : ISolicitudPurgaRepository
{
    /// <summary>
    /// Una solicitud sigue "abierta" mientras no se haya ejecutado ni
    /// cancelado: en cualquiera de esos tres estados hay una propuesta viva
    /// sobre la mesa y no procede levantar otra igual.
    /// </summary>
    private static readonly EstadoSolicitudPurga[] EstadosAbiertos =
    [
        EstadoSolicitudPurga.PendienteDeRevision,
        EstadoSolicitudPurga.TenantAvisado,
        EstadoSolicitudPurga.Programada
    ];

    public async Task<SolicitudPurga?> ObtenerPorIdAsync(Guid id, CancellationToken cancellationToken = default)
    {
        // La ejecución y el cierre abren cada uno su transacción. Dos reintentos no pueden
        // registrar resultados distintos, ni reutilizar el estado rastreado antes de esperar.
        if (dbContext.Database.CurrentTransaction is not null)
            await CandadoTransaccionalDeTenant.TomarAsync(dbContext, $"app.purga:{id:N}", cancellationToken);
        var solicitudes = await dbContext.ListarActualesAsync(dbContext.SolicitudesPurga, s => s.Id == id, cancellationToken);
        return solicitudes.SingleOrDefault();
    }

    public Task<bool> ExisteAbiertaAsync(TipoDatoPurgable tipoDato, CancellationToken cancellationToken = default) =>
        dbContext.SolicitudesPurga.AnyAsync(
            s => s.TipoDato == tipoDato && EstadosAbiertos.Contains(s.Estado), cancellationToken);

    public async Task<IReadOnlyList<SolicitudPurga>> ObtenerPendientesAsync(CancellationToken cancellationToken = default) =>
        await dbContext.SolicitudesPurga
            .Where(s => EstadosAbiertos.Contains(s.Estado))
            .OrderBy(s => s.DetectadaEnUtc)
            .ToListAsync(cancellationToken);

    public async Task<IReadOnlyList<SolicitudPurga>> ObtenerEjecutablesAsync(
        DateOnly hoy, CancellationToken cancellationToken = default) =>
        await dbContext.SolicitudesPurga
            .Where(s => s.Estado == EstadoSolicitudPurga.Programada
                        && s.FechaEjecucionProgramada != null
                        && s.FechaEjecucionProgramada <= hoy)
            .ToListAsync(cancellationToken);

    public void Agregar(SolicitudPurga solicitud) => dbContext.SolicitudesPurga.Add(solicitud);

    public async Task<IReadOnlySet<Guid>> ConLoteDeArchivosAsync(
        IReadOnlyCollection<Guid> solicitudes, CancellationToken cancellationToken) =>
        await dbContext.EventosDeTipo(ObjetivoPurgaRegistrado.TipoEvento)
            .Where(e => solicitudes.Contains(e.AgregadoId))
            .Select(e => e.AgregadoId).Distinct().ToHashSetAsync(cancellationToken);

    public void AgregarTrabajadoresPropuestos(SolicitudPurga solicitud, IReadOnlyCollection<Guid> ids)
    {
        if (solicitud.TipoDato != TipoDatoPurgable.TrabajadoresDadosDeBaja || solicitud.RegistrosAfectados != ids.Count
            || ids.Contains(Guid.Empty) || ids.Distinct().Count() != ids.Count)
            throw new InvalidOperationException("La lista de Trabajadores no concuerda con la propuesta.");

        foreach (var id in ids)
            new ObjetivoPurgaRegistrado(solicitud.Id, id, ids.Count, null, ids.Count).Registrar(dbContext);
    }

    public async Task<IReadOnlySet<Guid>> TrabajadoresPropuestosAsync(
        Guid tenantId, Guid solicitudId, CancellationToken cancellationToken)
    {
        var lote = await ObjetivoPurgaRegistrado.LeerLoteAsync(dbContext, tenantId, solicitudId, cancellationToken);
        if (lote.Any(f => f.ApunteId is not null || f.Candidatos != lote.Count))
            throw new InvalidOperationException("El lote no corresponde a una propuesta de Trabajadores.");
        return lote.Select(f => f.ObjetivoId).ToHashSet();
    }

    public void AgregarDocumentosPropuestos(IEnumerable<DocumentoPropuestoPurga> propuestos) =>
        dbContext.DocumentosPropuestosPurga.AddRange(propuestos);

    public void AgregarIncidencia(IncidenciaPurga incidencia) => dbContext.IncidenciasPurga.Add(incidencia);

    public Task BorrarPerfilesTrabajadorAsync(
        Guid tenantId, IReadOnlyList<Guid> trabajadorIds, CancellationToken cancellationToken) =>
        dbContext.BorrarPerfilesTrabajadorAsync(tenantId, trabajadorIds, cancellationToken);
}
