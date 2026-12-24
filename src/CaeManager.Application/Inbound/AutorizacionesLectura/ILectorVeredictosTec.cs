using CaeManager.Domain.Inbound.EvidenciasInbound;

namespace CaeManager.Application.Inbound.AutorizacionesLectura;

/// <summary>
/// Lectura inversa X-2 de la demo Inbound (P0b): el veredicto que los Tenants TCE dieron sobre los Documentos del Tenant TEC
/// del contexto firmado, por las versiones v2 y v3 de la lectura de veredictos.
/// Solo evidencias cuyo origen es el Tenant TEC, solo por contratos de acceso que
/// pasan el gate D10 (Activo, con una participación vigente de ese Tenant TEC, dentro de sus fechas y con la línea Inbound
/// vigente del Tenant TCE) y, si la evidencia es de un Trabajador, solo con una asignación vigente y Confirmada de ese
/// Trabajador, vivo, al contrato y a su Centro (C4). No recibe ningún Tenant: lo pone el contexto firmado. Lo consume
/// <c>ObtenerRequerimientosTecQuery</c>.
/// </summary>
public interface ILectorVeredictosTec
{
    Task<IReadOnlyList<VeredictoTecDto>> VeredictosAsync(CancellationToken cancellationToken = default);
    Task<IReadOnlyList<VeredictoConEnlaceTec>> VeredictosConEnlacesAsync(CancellationToken cancellationToken = default);
}

/// <summary>Original anterior de la misma cadena, solo si ambos veredictos son visibles.</summary>
public sealed record VeredictoConEnlaceTec(VeredictoTecDto Veredicto, Guid? DocumentoAnteriorId)
{
    public OriginalDeBajaTec? Baja { get; init; }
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

    /// <summary>
    /// Los niveles visibles de este mismo contrato que el tipo adjudicado cubre por una equivalencia que ese Tenant TCE declara, sin
    /// los del propio tipo. Vacía también si la función no trae el dato: entonces un equivalente ya decidido no cubre nada.
    /// </summary>
    public IReadOnlyList<Guid> RequisitosPorEquivalencia { get; init; } = [];

    /// <summary>
    /// La evidencia está Aceptada y es de salud: no se dice qué niveles cubre, para no revelar su resultado, y como equivalente
    /// sigue pendiente de validar. Una Rechazada de salud no va reservada: se comporta como la del tipo pedido.
    /// </summary>
    public bool EquivalenciaReservada { get; init; }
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
