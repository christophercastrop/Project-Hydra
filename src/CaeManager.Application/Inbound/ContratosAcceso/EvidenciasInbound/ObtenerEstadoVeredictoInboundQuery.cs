using CaeManager.Application.Common;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.ContratosAcceso.LecturaInbound;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Domain.Inbound.EvidenciasInbound;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Inbound.ContratosAcceso.EvidenciasInbound;

/// <summary>
/// En qué quedó un veredicto previo (B-22), leído de la base: la pantalla lo pregunta después de pedir que se aplique, en vez de
/// darlo por hecho. Nulo sin <see cref="CapacidadInbound.ValidarInbound"/>, si su contrato queda fuera de la Asignación de
/// Cartera de quien pregunta y si no existe, sin distinguirlos.
/// </summary>
[AreaDelEncargo("ContratosAcceso")]
public record ObtenerEstadoVeredictoInboundQuery(Guid VeredictoId) : IRequest<EstadoVeredictoInbound?>;

public class ObtenerEstadoVeredictoInboundQueryHandler(
    IAutorizacionInbound autorizacionInbound,
    IContratosAccesoQueryContext contratosContext,
    IAlcanceDatosService alcanceDatos,
    ICurrentUserService currentUser,
    IVeredictosInboundQueryContext veredictosContext)
    : IRequestHandler<ObtenerEstadoVeredictoInboundQuery, EstadoVeredictoInbound?>
{
    public async Task<EstadoVeredictoInbound?> Handle(ObtenerEstadoVeredictoInboundQuery request, CancellationToken cancellationToken)
    {
        if (!await autorizacionInbound.TieneAsync(CapacidadInbound.ValidarInbound, cancellationToken))
            return null;

        var legibles = await LecturaInboundAutoridad.LegiblesAsync(contratosContext.ContratosAcceso, alcanceDatos, currentUser, cancellationToken);
        return await veredictosContext.VeredictosInbound
            .Where(v => v.Id == request.VeredictoId && legibles.Any(c => c.Id == v.ContratoAccesoId))
            .Select(v => (EstadoVeredictoInbound?)v.Estado)
            .FirstOrDefaultAsync(cancellationToken);
    }
}
