using System.Text.RegularExpressions;
using Microsoft.Playwright;
using static Microsoft.Playwright.Assertions;

namespace CaeManager.E2ETests;

/// <summary>El alta de contrato de acceso en tres pasos y su listado, tal como los recorre una persona.</summary>
internal static class AltaContratoE2E
{
    private const float EsperaMs = 30_000;

    public static async Task<ILocator> AbrirAsync(IPage pagina)
    {
        await pagina.Locator(".cabecera-listado-primaria").GetByRole(AriaRole.Button, new() { Name = "Dar de alta contrato", Exact = true }).ClickAsync();
        var alta = pagina.GetByRole(AriaRole.Dialog, new() { Name = "Dar de alta un contrato de acceso", Exact = true });
        await Expect(alta).ToBeVisibleAsync(new() { Timeout = EsperaMs });
        return alta;
    }

    /// <summary>Elige por razón social: el nombre accesible de la opción lleva detrás el CIF, así que no vale el nombre exacto.</summary>
    public static async Task ElegirEmpresaAsync(ILocator alta, string razonSocial)
    {
        var combo = Empresa(alta);
        await Expect(combo).ToBeVisibleAsync(new() { Timeout = EsperaMs });
        var lista = await combo.GetAttributeAsync("aria-controls");
        await combo.ClickAsync();
        await alta.Page.Locator($"input.csa-buscador[aria-controls='{lista}']").FillAsync(razonSocial);
        await alta.Page.Locator($"[id='{lista}']").GetByRole(AriaRole.Option, new() { Name = razonSocial }).ClickAsync();
        await EsperarEmpresaElegidaAsync(alta, razonSocial);
    }

    public static Task EsperarEmpresaElegidaAsync(ILocator alta, string razonSocial) =>
        Expect(Empresa(alta)).ToContainTextAsync(razonSocial, new() { Timeout = EsperaMs });

    /// <summary>Con el contacto ya escrito, el alta de la Empresa avanza sola al paso del contrato; sin él, se queda en el primero.</summary>
    public static async Task DarDeAltaEmpresaAsync(ILocator alta, string cif, string razonSocial)
    {
        // Sin ninguna Empresa contratista en la lista, el formulario ya sale abierto.
        var abrir = alta.Locator("[data-pieza=abrir-alta-empresa]").GetByRole(AriaRole.Button);
        var nueva = alta.Locator("[data-pieza=alta-empresa-contratista]");
        await Expect(abrir.Or(nueva)).ToBeVisibleAsync(new() { Timeout = EsperaMs });
        if (await abrir.IsVisibleAsync()) await abrir.ClickAsync();
        await nueva.GetByLabel("CIF o NIF").FillAsync(cif);
        await nueva.GetByLabel("Razón social").FillAsync(razonSocial);
        await Ayudas.CompletarActividadYPrevencionAsync(nueva.Page);
        await PulsarAsync(alta, "Dar de alta Empresa contratista");
    }

    public static async Task RellenarContactoAsync(ILocator alta, string nombre, string correo)
    {
        var contacto = alta.Locator("[data-pieza=contacto-contratista]");
        await contacto.GetByLabel("Persona de contacto de este contrato").FillAsync(nombre);
        await contacto.GetByLabel("Correo del contacto").FillAsync(correo);
    }

    public static Task ContinuarAlContratoAsync(ILocator alta) => PulsarAsync(alta, "Continuar al contrato");

    /// <summary>Rellena el segundo paso, acepta los requisitos sin tocarlos, da de alta el contrato y cierra su vista rápida. Devuelve el Centro elegido.</summary>
    public static async Task<string> TerminarAsync(ILocator alta, string centro, DateOnly inicio, DateOnly fin, string? nombre = null, string? notas = null)
    {
        // Con Centros de varios Clientes, el rótulo lleva detrás el nombre del Cliente.
        var casilla = alta.Locator("[data-pieza=centros]")
            .GetByRole(AriaRole.Checkbox, new() { NameRegex = new Regex($"^{Regex.Escape(centro)}( · .*)?$") });
        await casilla.CheckAsync(new() { Timeout = EsperaMs });
        var centroId = await casilla.GetAttributeAsync("data-centro") ?? throw new InvalidOperationException("Falta el identificador del Centro.");
        if (nombre is not null) await alta.Locator("[data-pieza=nombre-contrato]").FillAsync(nombre);
        await Ayudas.RellenarFechaAsync(alta.GetByLabel("Inicio", new() { Exact = true }), inicio);
        await Ayudas.RellenarFechaAsync(alta.GetByLabel("Fin (opcional)", new() { Exact = true }), fin);
        if (notas is not null)
            await alta.Locator($"[data-notas-centro='{centroId}']").GetByRole(AriaRole.Textbox).FillAsync(notas);

        await PulsarAsync(alta, "Revisar requisitos");
        await PulsarAsync(alta, "Dar de alta contrato");
        await Expect(alta).ToBeHiddenAsync(new() { Timeout = EsperaMs });
        await CerrarVistaRapidaAsync(alta.Page, notas);
        return centroId;
    }

    /// <summary>Al dar de alta un solo contrato se abre su vista rápida, que tapa el final de las filas: se comprueban las notas guardadas y se cierra.</summary>
    private static async Task CerrarVistaRapidaAsync(IPage pagina, string? notas)
    {
        var panel = pagina.GetByRole(AriaRole.Complementary, new() { Name = "Panel de contexto — Contrato de acceso", Exact = true });
        await Expect(panel).ToBeVisibleAsync(new() { Timeout = EsperaMs });
        if (notas is not null)
        {
            var campo = panel.Locator(".campo-info").Filter(new() { Has = pagina.GetByText("Notas", new() { Exact = true }) });
            await Expect(campo.Locator(".campo-info-valor")).ToHaveTextAsync(notas, new() { Timeout = EsperaMs });
        }
        await panel.GetByRole(AriaRole.Button, new() { Name = "Cerrar panel de contexto", Exact = true }).ClickAsync(new() { Timeout = EsperaMs });
        await Expect(panel).ToBeHiddenAsync(new() { Timeout = EsperaMs });
    }

    /// <summary>Filas del listado con esa Empresa contratista y ese Centro; con <paramref name="estado"/>, solo las que están en él.</summary>
    public static ILocator Filas(IPage pagina, string empresa, string centro, string? estado = null)
    {
        var filas = ConCelda(ConCelda(pagina.Locator("tr[data-contrato]"), empresa), centro);
        return estado is null ? filas : ConCelda(filas, estado);

        ILocator ConCelda(ILocator origen, string nombre) =>
            origen.Filter(new() { Has = pagina.GetByRole(AriaRole.Cell, new() { Name = nombre }) });
    }

    public static async Task<string> IdAsync(ILocator fila) =>
        await fila.GetAttributeAsync("data-contrato", new() { Timeout = EsperaMs })
            ?? throw new InvalidOperationException("Falta el identificador del contrato.");

    public static Task EsperarEstadoAsync(ILocator fila, string estado) =>
        Expect(fila.Locator(".col-estado")).ToContainTextAsync(estado, new() { Timeout = EsperaMs });

    /// <summary>El nombre de la fila abre la vista rápida; a la ficha se llega por el enlace del final.</summary>
    public static Task AbrirFichaAsync(ILocator fila) => fila.Locator("a.boton-360-pagina").ClickAsync();

    private static ILocator Empresa(ILocator alta) => alta.GetByRole(AriaRole.Combobox, new() { Name = "Empresa contratista" });

    private static Task PulsarAsync(ILocator alta, string nombre) =>
        alta.GetByRole(AriaRole.Button, new() { Name = nombre, Exact = true }).ClickAsync(new() { Timeout = EsperaMs });
}
