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
    /// Avisos de veredicto v2 conservados para reconstruir los cambios de una misma evidencia, incluidos los ya despachados.
    /// La bandeja de salida es aquí la fuente de los veredictos anteriores: una retención que purgue los avisos despachados
    /// tiene que conservar estos o llevarlos antes a un historial propio. La evidencia solo guarda sus dos últimos veredictos
    /// (la validación y el rechazo más recientes): sin los avisos, la reconstrucción da la evidencia por no aceptada en
    /// cualquier corte anterior a ambos. Falla cerrado: nunca acredita de más, aunque pueda dejar sin acreditar un tramo
    /// en que sí estuvo aceptada.
    /// </summary>
    Task<List<string>> LeerVeredictosAsync(Guid contratoId, CancellationToken cancellationToken);
    void Agregar(EstadoCumplimientoInbound estado);
    void Agregar(CambioCumplimientoInbound cambio);
}
