using CaeManager.Application.Common;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Tenants.Encargo;
using MediatR;

namespace CaeManager.Application.Inbound.ContratosAcceso.Alcance;

/// <summary>
/// La cobertura de la propia persona con papel Inbound, que solo existe dentro de una petición de Inbound
/// (<see cref="AmbitoPeticionInbound"/>). Sin <see cref="CapacidadInbound.LeerInbound"/> no alcanza nada. No devuelve datos
/// del Tenant.
/// </summary>
[AreaDelEncargo("ContratosAcceso")]
public record ObtenerCoberturaPropiaInboundQuery : IRequest<CoberturaDeAlcance>;

public class ObtenerCoberturaPropiaInboundQueryHandler(
    IAlcanceDatosService alcanceDatos, IAutorizacionInbound autorizacionInbound)
    : IRequestHandler<ObtenerCoberturaPropiaInboundQuery, CoberturaDeAlcance>
{
    public async Task<CoberturaDeAlcance> Handle(ObtenerCoberturaPropiaInboundQuery request, CancellationToken cancellationToken) =>
        await autorizacionInbound.TieneAsync(CapacidadInbound.LeerInbound, cancellationToken)
            ? await CoberturaDeAlcance.LeerAsync(alcanceDatos, cancellationToken)
            : CoberturaDeAlcance.Ninguna;
}

/// <summary>Pide la consulta por el pipeline, que es quien fija el ámbito de Inbound.</summary>
public sealed class LectorCoberturaInbound(ISender mediador) : ILectorCoberturaInbound
{
    public Task<CoberturaDeAlcance> LeerAsync(CancellationToken cancellationToken) =>
        mediador.Send(new ObtenerCoberturaPropiaInboundQuery(), cancellationToken);
}
