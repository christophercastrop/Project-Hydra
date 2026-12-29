namespace CaeManager.Domain.Inbound.EvidenciasInbound;

/// <summary>
/// Lo que la valoración de requisitos lee de una <see cref="EvidenciaInbound"/>. Lo cumplen la entidad y la proyección con la
/// que se cargan los lotes de varios contratos, que no trae el archivo, la huella ni el motivo del rechazo. Si una regla
/// necesita otro dato, se añade aquí y la proyección deja de compilar hasta leerlo.
/// </summary>
public interface IEvidenciaValorable
{
    Guid Id { get; }
    Guid TenantId { get; }
    Guid Version { get; }
    Guid ContratoAccesoId { get; }
    Guid TenantOrigenId { get; }
    Guid DocumentoOrigenId { get; }
    Guid? EvidenciaAnteriorId { get; }
    Guid? CorrigeEvidenciaId { get; }
    Guid TipoDocumentoId { get; }
    Guid? TrabajadorOrigenId { get; }
    string SujetoNombre { get; }
    string? SujetoDocumentoIdentidad { get; }
    DateOnly FechaEmision { get; }
    DateOnly? FechaVencimiento { get; }
    bool SoloConclusionAptitud { get; }
    ConclusionAptitud? ConclusionAptitud { get; }
    DateTime ValidadaEnUtc { get; }
    DateTime? SubidoEnUtc { get; }
    EstadoEvidenciaInbound Estado { get; }

    /// <summary>Un «No apto» Rechazado que sigue bloqueando porque su corrección no está Aceptada. La entidad sola no lo sabe.</summary>
    bool EnCorreccion => false;
}
