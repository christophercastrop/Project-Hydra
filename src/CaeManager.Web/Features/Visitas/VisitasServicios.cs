using CaeManager.Web.Features.Centros.Components;
using CaeManager.Web.Features.Visitas.Components;

namespace CaeManager.Web.Features.Visitas;

/// <summary>Lo que Visitas aporta a pantallas del Núcleo.</summary>
public static class VisitasServicios
{
    public static IServiceCollection Registrar(IServiceCollection servicios)
    {
        servicios.AddSingleton(new BloqueComoSeEntraDeCentro(typeof(ComoSeEntraEnCentro)));
        return servicios;
    }
}
