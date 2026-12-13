using CaeManager.Application.Common;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.ContratosAcceso.Queries.ContarAsignacionesPendientes;
using CaeManager.Web.Components.Layout;
using MediatR;

namespace CaeManager.Web.Features.Inbound.ContratosAcceso.Servicios;

public sealed class ContadorAsignacionesPendientesConBackend(
    IAutorizacionInbound autorizacion, IMediator mediador, PuertaAccesoDatos puerta)
    : IContadorAsignacionesPendientesMenu
{
    public async Task<int?> ObtenerAsync(CancellationToken cancellationToken)
    {
        // Con una Asignación de Operación seleccionada, la capacidad lee del DbContext del circuito.
        // MediatR adquiere la puerta por su cuenta.
        if (!await puerta.EjecutarAsync(
            () => autorizacion.TieneAsync(CapacidadInbound.GestionarInbound, cancellationToken), cancellationToken))
            return null;

        return await mediador.Send(new ContarAsignacionesPendientesQuery(), cancellationToken);
    }
}
