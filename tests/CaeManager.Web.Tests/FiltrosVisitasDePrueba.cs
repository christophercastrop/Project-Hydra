using AngleSharp.Dom;
using Bunit;
using Microsoft.AspNetCore.Components.Web;
using Visitas = CaeManager.Web.Features.Visitas.Pages.Visitas;

namespace CaeManager.Web.Tests;

/// <summary>
/// Los filtros del listado de Visitas son pastillas de <c>BarraFiltros</c>: cada una es un menú cuyas
/// opciones (<c>menuitemradio</c>) viven en el panel que señala su <c>aria-controls</c>. «Solo activas»
/// y «Solo urgentes» ofrecen «No» y «Sí»; el orden está en «Más filtros». Varias pastillas repiten los
/// textos «Sí» y «No», así que la opción se busca siempre dentro de su pastilla.
/// </summary>
internal static class FiltrosVisitasDePrueba
{
    public static async Task<IElement> PastillaAsync(IRenderedComponent<Visitas> cut, string etiqueta)
    {
        if (etiqueta is "Solo activas" or "Solo urgentes" or "Notificada al titular del Centro")
        {
            var mas = cut.FindAll(".menu-acciones-disparador-pastilla").Single(b => b.GetAttribute("aria-label") == "Más filtros");
            if (mas.GetAttribute("aria-expanded") != "true") await mas.ClickAsync();
        }
        return cut.FindAll(".menu-acciones-disparador-pastilla")
            .Single(b => b.GetAttribute("aria-label") is { } nombre &&
                (nombre == etiqueta || nombre.StartsWith(etiqueta + ": ", StringComparison.Ordinal) || nombre.StartsWith(etiqueta + " · ", StringComparison.Ordinal)));
    }

    /// <summary>El panel del menú solo existe con la pastilla abierta: se abre si hace falta.</summary>
    public static async Task<IElement> AbrirPastillaAsync(IRenderedComponent<Visitas> cut, string etiqueta)
    {
        var boton = await PastillaAsync(cut, etiqueta);
        if (boton.GetAttribute("aria-expanded") != "true")
            await boton.ClickAsync();
        return await PastillaAsync(cut, etiqueta);
    }

    public static async Task ElegirAsync(IRenderedComponent<Visitas> cut, string etiqueta, string opcion)
    {
        var boton = await AbrirPastillaAsync(cut, etiqueta);
        var elemento = cut.Find("#" + boton.GetAttribute("aria-controls")).QuerySelectorAll("[role=menuitemradio], [role=menuitemcheckbox]")
            .Single(o => o.TextContent.Trim() == opcion);
        await elemento.ClickAsync(new MouseEventArgs());
    }
}
