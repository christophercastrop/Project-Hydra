using CaeManager.Application.Cumplimiento.AceptacionContractual;
using CaeManager.Application.Cumplimiento.Queries.ObtenerEstadoAceptacionTerminos;
using MediatR;

namespace CaeManager.Web.Features.Cumplimiento;

/// <summary>
/// Las dos ventanas obligatorias de la entrada (términos personales y documentos contractuales), para quien tiene que esperar
/// a que se cierren antes de enseñar la suya: si queda alguna y cuándo se cierra una, sin esperar a una navegación.
/// </summary>
public sealed class VentanasObligatorias(IMediator mediator)
{
    public event Action? Cerrada;

    public void AvisarCierre() => Cerrada?.Invoke();

    public async Task<bool> QuedaAlgunaAsync() =>
        await mediator.Send(new ObtenerEstadoAceptacionTerminosQuery())
        || (await mediator.Send(new ObtenerAceptacionesContractualesPendientesQuery())).Count > 0;
}
