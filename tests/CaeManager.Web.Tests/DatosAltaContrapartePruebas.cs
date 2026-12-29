using Bunit;
using CaeManager.Web.Components;
using Microsoft.AspNetCore.Components;

namespace CaeManager.Web.Tests;

internal static class DatosAltaContrapartePruebas
{
    internal static async Task CompletarActividadYPrevencionAsync(this IRenderedComponent<IComponent> cut)
    {
        await cut.InvokeAsync(() => cut.FindComponent<CampoActividadAlta>().Instance.ValorChanged.InvokeAsync("43.21"));
        await cut.InvokeAsync(() => cut.FindComponent<CampoPrevencionAlta>().Instance.ValorChanged.InvokeAsync("No tiene SPA"));
    }
}
