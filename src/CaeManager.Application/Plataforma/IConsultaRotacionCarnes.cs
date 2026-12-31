namespace CaeManager.Application.Plataforma;

/// <summary>Sin clave activa y con llavero ilegible son estados distintos. Ninguno equivale a cualquier clave.</summary>
public sealed record ClaveCarnesObservada(string? Kid, string? VersionIlegible = null)
{
    public bool Ilegible => VersionIlegible is not null;
}

public sealed record RotacionCarnesAuditada(Guid ActorUsuarioId, DateTime FechaUtc, bool Emergencia, string? Kid);

/// <summary>Activa es null si no se pudo observar el fichero. En ese caso solo se muestra la auditoría.</summary>
public sealed record EstadoRotacionCarnes(
    ClaveCarnesObservada? Activa, DateTime? CreadaUtc, RotacionCarnesAuditada? Ultima);

/// <summary>Solo metadatos de la firma y de la última rotación. Sin autorización completa devuelve null.</summary>
public interface IConsultaRotacionCarnes
{
    Task<EstadoRotacionCarnes?> ConsultarAsync(CancellationToken cancellationToken = default);
}
