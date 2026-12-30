using CaeManager.Domain.Inbound.EvidenciasInbound;

namespace CaeManager.Application.Inbound.AutorizacionesLectura;

/// <summary>
/// Lectura inversa X-2 de la demo Inbound (P0b): el veredicto que los Tenants TCE dieron sobre los Documentos del Tenant TEC
/// del contexto firmado, con una lectura básica y otra con enlaces y cobertura por nivel.
/// Solo evidencias cuyo origen es el Tenant TEC, solo por contratos de acceso que
/// pasan el gate D10 (Activo, con una participación vigente de ese Tenant TEC, dentro de sus fechas y con la línea Inbound
/// vigente del Tenant TCE) y, si la evidencia es de un Trabajador, solo con una asignación vigente y Confirmada de ese
/// Trabajador, vivo, al contrato y a su Centro (C4). No recibe ningún Tenant: lo pone el contexto firmado. Lo consume
/// <c>ObtenerRequerimientosTecQuery</c>.
/// </summary>
public interface ILectorVeredictosTec
{
    /// <summary>
    /// El lector distingue los niveles cubiertos por equivalencia y las aceptaciones reservadas.
    /// Es una garantía del lector incluso sin filas. Las funciones v2 y v3 no la ofrecen.
    /// </summary>
    bool DevuelveCoberturaPorEquivalencia => false;

    Task<IReadOnlyList<VeredictoTecDto>> VeredictosAsync(CancellationToken cancellationToken = default);
    Task<IReadOnlyList<VeredictoConEnlaceTec>> VeredictosConEnlacesAsync(CancellationToken cancellationToken = default);
}

/// <summary>Original anterior de la misma cadena, solo si ambos veredictos son visibles.</summary>
public sealed record VeredictoConEnlaceTec(VeredictoTecDto Veredicto, Guid? DocumentoAnteriorId)
{
    public OriginalDeBajaTec? Baja { get; init; }

    /// <summary>Niveles específicos visibles para los que la aceptación previa respeta CA-16.</summary>
    public IReadOnlyList<Guid> GeneralesAdmitidos { get; init; } = [];

    /// <summary>Niveles visibles del contrato que admiten el tipo adjudicado a este original.</summary>
    public IReadOnlyList<Guid> RequisitosPorEquivalencia { get; init; } = [];

    /// <summary>Una aceptación de salud no revela qué niveles cubre.</summary>
    public bool EquivalenciaReservada { get; init; }

    public bool CubrePorEquivalencia(Guid contratoAccesoId, Guid documentoOrigenId, Guid requisitoId) =>
        !EquivalenciaReservada && Veredicto.ContratoAccesoId == contratoAccesoId
        && Veredicto.DocumentoOrigenId == documentoOrigenId && RequisitosPorEquivalencia.Contains(requisitoId);
}

/// <summary>Datos mínimos para aplicar el mismo sujeto, tipo propio y corte de reingreso a una aceptación de baja.</summary>
public sealed record OriginalDeBajaTec(Guid TipoDocumentoId, Guid? TrabajadorId, Guid? EmpresaId, DateTime CreadoEnUtc);

/// <summary>Los dos veredictos que una evidencia Inbound puede tener.</summary>
public enum EstadoVeredictoTec
{
    Aceptada = 0,
    Rechazada = 1
}

/// <summary>
/// Un veredicto sobre un Documento del Tenant TEC (P-4: sin ninguna identidad de Gestor CAE ni de otra persona).
/// <see cref="TipoDocumentoId"/> es el tipo del catálogo del Tenant TCE que el validador adjudicó: con el contrato y el
/// Documento de origen, la clave con la que se cruza el veredicto con el requerimiento. <see cref="CausaRechazo"/> y
/// <see cref="MotivoRechazo"/> solo llegan con <see cref="EstadoVeredictoTec.Rechazada"/>, y nunca en una evidencia de salud
/// (art. 9 RGPD). <see cref="FechaVeredictoUtc"/> es la del rechazo o la de la última validación.
/// <see cref="FechaEmision"/> y <see cref="FechaVencimiento"/> son las transcritas en la evidencia que recibió el veredicto.
/// Ambas se omiten en los rechazos de salud.
/// <see cref="TipoTceAdmiteTolerancia"/> indica si el tipo adjudicado del catálogo del Tenant TCE admite tolerancia (R-6)
/// para una evidencia Aceptada.
/// </summary>
public sealed record VeredictoTecDto(
    Guid ContratoAccesoId,
    Guid DocumentoOrigenId,
    Guid TipoDocumentoId,
    EstadoVeredictoTec Estado,
    CausaRechazoEvidenciaInbound? CausaRechazo,
    string? MotivoRechazo,
    DateTime FechaVeredictoUtc,
    DateOnly? FechaEmision,
    DateOnly? FechaVencimiento,
    bool TipoTceAdmiteTolerancia)
{
    public IReadOnlyList<RevisionNivelTecDto>? Revisiones { get; init; }
}

public enum EstadoRevisionNivelTec
{
    Pendiente,
    Validada,
    Rechazada,
    Incompleta
}

/// <summary>Solo se comunica la revisión vigente de un nivel visible para el sujeto de este original.</summary>
public sealed record RevisionNivelTecDto(Guid RequisitoId, EstadoRevisionNivelTec Estado, DateTime FechaUtc, bool Conservada);
