using CaeManager.Domain.Inbound.Cumplimiento;

namespace CaeManager.Application.Inbound.ContratosAcceso.Cumplimiento;

public interface IEstadoCumplimientoInboundQueryContext
{
    IQueryable<EstadoCumplimientoInbound> EstadosCumplimientoInbound { get; }
    IQueryable<CambioCumplimientoInbound> CambiosCumplimientoInbound { get; }
}

public interface IEstadoCumplimientoInboundContext
{
    Task SerializarRecalculoAsync(Guid contratoId);
    /// <summary>
    /// Avisos de veredicto del contrato (v1 y v2), incluidos los ya despachados, con el instante en que
    /// <paramref name="suscriptor"/> los procesó (la marca que el despachador guarda con su efecto) o nulo si aún no.
    /// De ellos sale el día de proceso de un veredicto favorable, que acota desde cuándo cuenta su evidencia al
    /// reconciliar un día pasado. La bandeja de salida es aquí la fuente: una retención que purgue los avisos despachados
    /// tiene que conservar estos, con sus marcas, o llevarlos antes a un historial propio. Sin el aviso, un veredicto cuenta
    /// desde su día.
    /// </summary>
    Task<List<AvisoDeVeredictoInbound>> LeerAvisosDeVeredictoAsync(Guid contratoId, string suscriptor, CancellationToken cancellationToken);
    void Agregar(EstadoCumplimientoInbound estado);
    void Agregar(CambioCumplimientoInbound cambio);
}

/// <summary>Un aviso de veredicto conservado y, si ya lo procesó el suscriptor, cuándo.</summary>
public sealed record AvisoDeVeredictoInbound(
    Guid EventoId, short VersionEsquema, DateTime OcurridoEnUtc, string Payload, DateTime? ProcesadoEnUtc);
