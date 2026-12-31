namespace CaeManager.Domain.Retencion;

public interface ISolicitudPurgaRepository
{
    Task<SolicitudPurga?> ObtenerPorIdAsync(Guid id, CancellationToken cancellationToken = default);

    /// <summary>
    /// Si ya hay una propuesta sin resolver para esa categoría — pendiente de
    /// revisión, avisada o programada. Evita que repetir el barrido llene la
    /// bandeja de duplicados de lo mismo.
    /// </summary>
    Task<bool> ExisteAbiertaAsync(TipoDatoPurgable tipoDato, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<SolicitudPurga>> ObtenerPendientesAsync(CancellationToken cancellationToken = default);

    /// <summary>Las autorizadas cuya fecha ya llegó: lo único que puede ejecutarse.</summary>
    Task<IReadOnlyList<SolicitudPurga>> ObtenerEjecutablesAsync(DateOnly hoy, CancellationToken cancellationToken = default);

    void Agregar(SolicitudPurga solicitud);

    /// <summary>Guarda la lista de Documentos de una propuesta (<see cref="SolicitudPurga.DeDocumentos"/>).</summary>
    Task<IReadOnlySet<Guid>> ConLoteDeArchivosAsync(IReadOnlyCollection<Guid> solicitudes, CancellationToken cancellationToken);

    void AgregarTrabajadoresPropuestos(SolicitudPurga solicitud, IReadOnlyCollection<Guid> ids);

    Task<IReadOnlySet<Guid>> TrabajadoresPropuestosAsync(Guid tenantId, Guid solicitudId, CancellationToken cancellationToken);

    void AgregarDocumentosPropuestos(IEnumerable<DocumentoPropuestoPurga> propuestos);

    /// <summary>Registra un candidato que la ejecución no pudo suprimir — ver <see cref="IncidenciaPurga"/>.</summary>
    void AgregarIncidencia(IncidenciaPurga incidencia);

    /// <summary>Borra los perfiles del lote después de guardar la anonimización, dentro de la misma transacción.</summary>
    Task BorrarPerfilesTrabajadorAsync(
        Guid tenantId, IReadOnlyList<Guid> trabajadorIds, CancellationToken cancellationToken);
}
