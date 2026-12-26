using System.Linq.Expressions;
using CaeManager.Domain.Inbound.EvidenciasInbound;

namespace CaeManager.Application.Inbound.ContratosAcceso.AptosHoy;

/// <summary>
/// Copia de lectura de una evidencia con solo las columnas de <see cref="IEvidenciaValorable"/>. El historial de un Centro puede
/// tener decenas de miles de evidencias, y todas cuentan: un rechazo o una versión relevada cambian el resultado, así que se
/// acotan las columnas y no las filas. Es una clase, como la entidad: se compara por referencia y su texto no enumera los datos.
/// </summary>
internal sealed class EvidenciaValorable : IEvidenciaValorable
{
    public required Guid Id { get; init; }
    public required Guid TenantId { get; init; }
    public required Guid Version { get; init; }
    public required Guid ContratoAccesoId { get; init; }
    public required Guid TenantOrigenId { get; init; }
    public required Guid DocumentoOrigenId { get; init; }
    public required Guid? EvidenciaAnteriorId { get; init; }
    public required Guid TipoDocumentoId { get; init; }
    public required Guid? TrabajadorOrigenId { get; init; }
    public required string SujetoNombre { get; init; }
    public required string? SujetoDocumentoIdentidad { get; init; }
    public required DateOnly FechaEmision { get; init; }
    public required DateOnly? FechaVencimiento { get; init; }
    public required bool SoloConclusionAptitud { get; init; }
    public required ConclusionAptitud? ConclusionAptitud { get; init; }
    public required DateTime ValidadaEnUtc { get; init; }
    public required DateTime? SubidoEnUtc { get; init; }
    public required EstadoEvidenciaInbound Estado { get; init; }

    /// <summary>La proyección, traducible a SQL. Los filtros van antes, sobre la entidad.</summary>
    public static Expression<Func<EvidenciaInbound, EvidenciaValorable>> DeEvidencia { get; } = e => new EvidenciaValorable
    {
        Id = e.Id,
        TenantId = e.TenantId,
        Version = e.Version,
        ContratoAccesoId = e.ContratoAccesoId,
        TenantOrigenId = e.TenantOrigenId,
        DocumentoOrigenId = e.DocumentoOrigenId,
        EvidenciaAnteriorId = e.EvidenciaAnteriorId,
        TipoDocumentoId = e.TipoDocumentoId,
        TrabajadorOrigenId = e.TrabajadorOrigenId,
        SujetoNombre = e.SujetoNombre,
        SujetoDocumentoIdentidad = e.SujetoDocumentoIdentidad,
        FechaEmision = e.FechaEmision,
        FechaVencimiento = e.FechaVencimiento,
        SoloConclusionAptitud = e.SoloConclusionAptitud,
        ConclusionAptitud = e.ConclusionAptitud,
        ValidadaEnUtc = e.ValidadaEnUtc,
        SubidoEnUtc = e.SubidoEnUtc,
        Estado = e.Estado,
    };
}
