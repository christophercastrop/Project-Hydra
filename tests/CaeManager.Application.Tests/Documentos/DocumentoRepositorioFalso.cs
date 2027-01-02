using CaeManager.Domain.Documentos;

namespace CaeManager.Application.Tests.Documentos;

public class DocumentoRepositorioFalso : IDocumentoRepository
{
    public List<Documento> Documentos { get; } = [];

    /// <summary>Si se establece, la próxima llamada a <see cref="Agregar"/> la lanza en vez de agregar — para simular un fallo inesperado a mitad de construir un plan.</summary>
    public Exception? ExcepcionAlAgregar { get; set; }

    public Task<Documento?> ObtenerPorIdAsync(Guid id, CancellationToken cancellationToken = default) =>
        Task.FromResult(Documentos.FirstOrDefault(d => d.Id == id));

    public Task<Documento?> ObtenerPorIdActualizadoAsync(Guid id, CancellationToken cancellationToken = default) =>
        ObtenerPorIdAsync(id, cancellationToken);

    /// <summary>Si se establece, <see cref="PodriaExistirAsync"/> la lanza: para probar que una comprobación fallida no autoriza borrar.</summary>
    public Exception? ExcepcionAlComprobar { get; set; }

    public Task<bool> PodriaExistirAsync(Guid id, CancellationToken cancellationToken = default) =>
        ExcepcionAlComprobar is { } excepcion ? throw excepcion : Task.FromResult(Documentos.Any(d => d.Id == id));

    /// <summary>
    /// Lo que otra operación confirma en la base mientras se espera el candado. Solo lo ve la lectura «…Actualizado»,
    /// igual que EF, que no repone una instancia ya rastreada salvo que se relea.
    /// </summary>
    public Action<Documento>? CambioEnLaBase { get; set; }

    public Task<Documento?> ObtenerIncluidoEliminadoActualizadoAsync(Guid id, Guid? tenantId, CancellationToken cancellationToken = default)
    {
        var documento = Documentos.FirstOrDefault(d => d.Id == id && d.TenantId == tenantId);
        if (documento is not null)
            CambioEnLaBase?.Invoke(documento);
        return Task.FromResult(documento);
    }

    /// <summary>Lee de la base, como la lectura «…Actualizado»: también ve <see cref="CambioEnLaBase"/>.</summary>
    public Task<Documento?> ObtenerIncluidoEliminadoSinRastrearAsync(Guid id, Guid? tenantId, CancellationToken cancellationToken = default) =>
        ObtenerIncluidoEliminadoActualizadoAsync(id, tenantId, cancellationToken);

    /// <summary>
    /// Cuántas veces se pidió la lectura bloqueada. Aquí no hay bloqueo: que una sustitución posterior espere a que la
    /// transacción termine lo mide la integración (<c>GestionesAutomaticasBajoRlsTests</c>).
    /// </summary>
    public int LecturasBloqueadas { get; private set; }

    /// <summary>Lo que otra sesión confirma justo antes de que se tome el bloqueo: tras las guardas, antes de guardar.</summary>
    public Action<Documento>? AntesDeBloquear { get; set; }

    public Task<Documento?> BloquearYObtenerIncluidoEliminadoSinRastrearAsync(Guid id, Guid? tenantId, CancellationToken cancellationToken = default)
    {
        LecturasBloqueadas++;
        if (Documentos.FirstOrDefault(d => d.Id == id && d.TenantId == tenantId) is { } documento)
            AntesDeBloquear?.Invoke(documento);
        return ObtenerIncluidoEliminadoActualizadoAsync(id, tenantId, cancellationToken);
    }

    public Task<bool> HayEspecificoEnUsoAsync(Guid tipoDocumentoId, Guid? trabajadorId, Guid? empresaId, CancellationToken cancellationToken) =>
        Task.FromResult(Documentos.AsQueryable().ConflictosDeDestino(tipoDocumentoId, trabajadorId, empresaId).Any());

    public void Agregar(Documento documento)
    {
        if (ExcepcionAlAgregar is { } excepcion)
            throw excepcion;

        Documentos.Add(documento);
    }
}
