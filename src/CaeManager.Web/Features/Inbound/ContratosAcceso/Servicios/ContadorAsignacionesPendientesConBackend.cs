using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.ContratosAcceso.Queries.ContarAsignacionesPendientes;
using CaeManager.Web.Components.Layout;
using MediatR;

namespace CaeManager.Web.Features.Inbound.ContratosAcceso.Servicios;

public sealed class ContadorAsignacionesPendientesConBackend(IAutorizacionInbound autorizacion, IMediator mediador)
    : IContadorAsignacionesPendientesMenu
{
    public async Task<int?> ObtenerAsync(CancellationToken cancellationToken)
    {
        if (!await autorizacion.TieneAsync(CapacidadInbound.GestionarInbound, cancellationToken))
            return null;

        return await mediador.Send(new ContarAsignacionesPendientesQuery(), cancellationToken);
    }
}
