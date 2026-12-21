using CaeManager.Application.Comunicaciones.Queries.ObtenerConversacionesDeCentro;
using CaeManager.Web.Features.Centros.Components;
using CaeManager.Web.Features.Comunicaciones.Components;

namespace CaeManager.Web.Features.Comunicaciones;

/// <summary>Lo que Comunicaciones aporta a pantallas del Núcleo.</summary>
public static class ComunicacionesServicios
{
    public static IServiceCollection Registrar(IServiceCollection servicios)
    {
        servicios.AddSingleton(new PestanaConversacionesDeCentro(typeof(ConversacionesDeCentro),
            async (mediator, centroId, cancellationToken) =>
                await mediator.Send(new ObtenerConversacionesDeCentroQuery(centroId), cancellationToken)));
        return servicios;
    }
}
