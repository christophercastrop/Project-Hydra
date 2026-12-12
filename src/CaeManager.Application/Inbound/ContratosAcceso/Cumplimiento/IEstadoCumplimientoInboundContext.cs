using CaeManager.Domain.Inbound.Cumplimiento;

namespace CaeManager.Application.Inbound.ContratosAcceso.Cumplimiento;

public interface IEstadoCumplimientoInboundQueryContext
{
    /// <summary>Espera a que termine el recálculo que pudo observar el día antes de su cierre.</summary>
    Task EsperarRecalculoAsync(Guid contratoId);
    IQueryable<EstadoCumplimientoInbound> EstadosCumplimientoInbound { get; }
    IQueryable<CambioCumplimientoInbound> CambiosCumplimientoInbound { get; }
}

public interface IEstadoCumplimientoInboundContext
{
    Task SerializarRecalculoAsync(Guid contratoId);
    /// <summary>
    /// Avisos de veredicto del contrato (v1 y v2), incluidos los ya despachados, con el instante en que
    /// <paramref name="suscriptor"/> los procesó (la marca que el despachador guarda con su efecto) o nulo si aún no.
    /// Las marcas permiten comprobar el despacho. No determinan transiciones de días anteriores.
    /// </summary>
    Task<List<AvisoDeVeredictoInbound>> LeerAvisosDeVeredictoAsync(Guid contratoId, string suscriptor, CancellationToken cancellationToken);
    void Agregar(EstadoCumplimientoInbound estado);
    void Agregar(CambioCumplimientoInbound cambio);
}

/// <summary>Un aviso de veredicto conservado y, si ya lo procesó el suscriptor, cuándo.</summary>
public sealed record AvisoDeVeredictoInbound(
    Guid EventoId, short VersionEsquema, DateTime OcurridoEnUtc, string Payload, DateTime? ProcesadoEnUtc);
