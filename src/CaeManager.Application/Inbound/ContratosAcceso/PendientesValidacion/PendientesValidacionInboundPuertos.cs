using CaeManager.Domain.Inbound.PendientesValidacion;

namespace CaeManager.Application.Inbound.ContratosAcceso.PendientesValidacion;

/// <summary>
/// Lectura del índice de documentos por validar del Tenant TCE (B-21): solo metadatos de lo que la Empresa contratista subió y
/// aún no tiene veredicto. La usa el selector de reclamación para no reclamar lo ya subido (IN-D7). El Tenant del contexto y su
/// RLS acotan las filas; quien lee filtra además por los contratos de acceso que el actor ve.
/// </summary>
public interface IPendientesValidacionInboundQueryContext
{
    IQueryable<PendienteValidacionInbound> PendientesValidacionInbound { get; }
}
