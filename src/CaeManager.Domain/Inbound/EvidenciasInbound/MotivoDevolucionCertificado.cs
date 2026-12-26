namespace CaeManager.Domain.Inbound.EvidenciasInbound;

/// <summary>
/// Por qué se devuelve un certificado de aptitud a la Empresa contratista (Chris, 2026-12-26). Solo motivos fijos sobre sus
/// fechas: sin texto libre, para que ningún dato de salud acabe en el motivo.
/// </summary>
public enum MotivoDevolucionCertificado
{
    FechaEmision = 0,
    FechaVencimiento = 1,
    AmbasFechas = 2
}
