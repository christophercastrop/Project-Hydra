using Microsoft.Playwright;
using static Microsoft.Playwright.Assertions;

namespace CaeManager.E2ETests;

public partial class AccesoFisicoRecorridoE2ETests
{
    [Fact]
    public async Task El_aviso_de_Inicio_abre_el_requerimiento_del_mismo_Trabajador_y_Centro_de_Trabajo()
    {
        await using var contexto = await fixture.Browser.NewContextAsync();
        var pagina = await EntrarAsync(contexto, EmailUsuarioMoncayo);
        var requerimiento = await RequerimientoDeJavierAsync(pagina, "Entrega de EPI");

        await Ayudas.NavegarYEsperarAsync(pagina, $"{fixture.BaseUrl}/");
        var aviso = pagina.Locator($"a[href='/inbound/requerimientos?detalle={requerimiento}']");
        await Expect(aviso.Locator("strong")).ToHaveTextAsync("Entrega de EPI", new() { Timeout = EsperaMs });
        await Expect(aviso).ToContainTextAsync(Javier);
        await Expect(aviso).ToContainTextAsync(CentroZaragoza);
        await aviso.ClickAsync();
        var detalle = pagina.GetByRole(AriaRole.Dialog);
        await Expect(detalle).ToHaveAccessibleNameAsync("Entrega de EPI");
        await Expect(detalle).ToContainTextAsync(Javier);
        await Expect(detalle).ToContainTextAsync(CentroZaragoza);
        var subir = detalle.Locator("[data-accion=subir-requerimiento]");
        await Expect(subir).ToHaveAccessibleNameAsync("Subir documento");
        await subir.ClickAsync();
        await Expect(pagina).ToHaveURLAsync($"{fixture.BaseUrl}/inbound/requerimientos/{requerimiento}/subir");
        await Expect(pagina.Locator("[data-destino-especifico]")).ToContainTextAsync(CentroZaragoza);
    }

    [Fact]
    public async Task El_requisito_propio_exige_destinatario_y_el_tipo_del_catalogo_no_hereda_el_Centro()
    {
        await using var contexto = await fixture.Browser.NewContextAsync();
        var gestora = await EntrarAsync(contexto, EmailGestoraTce);
        await AbrirAsync(gestora, "plantillas");
        await gestora.Locator("[data-filtro-pantalla]").FillAsync(CentroZaragoza);
        var plantilla = gestora.Locator("[data-plantilla]");
        await Expect(plantilla).ToHaveCountAsync(1);
        await Expect(plantilla).ToContainTextAsync(CentroZaragoza);
        await plantilla.GetByRole(AriaRole.Button).ClickAsync();
        var panel = gestora.GetByRole(AriaRole.Dialog);
        await panel.Locator("a[href$='/requisitos?anadir=true']").ClickAsync();

        const string nombre = "Parte de montaje de prueba";
        var catalogo = panel.Locator("[data-pieza=catalogo-requisitos]");
        var buscar = catalogo.GetByRole(AriaRole.Searchbox);
        await catalogo.Locator("#cfg-elegir").ClickAsync();
        await buscar.FillAsync(nombre);
        var crear = catalogo.Locator("[data-accion=crear-requisito-propio]");
        await Expect(crear).ToHaveAccessibleNameAsync($"Crear el requisito propio {nombre}");
        await crear.ClickAsync();
        await panel.Locator("[data-pieza=descripcion-propia]").GetByRole(AriaRole.Textbox)
            .FillAsync("Justificante del montaje en la cubierta");

        var destino = panel.Locator("[data-pieza=ambito-documento]");
        var grupo = destino.GetByRole(AriaRole.Group);
        var elegido = grupo.GetByRole(AriaRole.Button, new() { Pressed = true });
        var guardar = panel.Locator("[data-estado] button");
        await Expect(guardar).ToHaveAccessibleNameAsync("Guardar");
        await Expect(grupo.GetByRole(AriaRole.Button)).ToHaveCountAsync(3);
        await Expect(elegido).ToHaveCountAsync(0);
        await Expect(guardar).ToBeDisabledAsync();
        await Expect(guardar).ToHaveAttributeAsync("title", "Elige para quién vale el documento.");

        var especifico = destino.Locator("[data-pieza=ambito-especifico]");
        var centro = grupo.Locator("[data-ambito-documento=EspecificoCentro]");
        var organizacion = grupo.Locator("[data-ambito-documento=EspecificoTce]");
        foreach (var (boton, opcion) in new[] { (organizacion, "Solo para tu organización"), (centro, "Solo para este Centro") })
        {
            await boton.ClickAsync();
            await Expect(elegido).ToHaveTextAsync(opcion);
            await Expect(especifico).ToContainTextAsync("Un documento general nuevo no cubrirá este requisito.");
            await Expect(especifico).ToContainTextAsync("no se podrá entrar");
            await Expect(guardar).ToBeEnabledAsync();
        }

        var obligatorio = panel.Locator("input[aria-describedby=e-obligatorio]");
        await obligatorio.UncheckAsync();
        await Expect(especifico).Not.ToContainTextAsync("no se podrá entrar");
        await Expect(especifico).ToContainTextAsync("Un documento general nuevo no cubrirá este requisito.");
        await obligatorio.CheckAsync();
        await Expect(especifico).ToContainTextAsync("no se podrá entrar");
        await grupo.Locator("[data-ambito-documento=GeneralTec]").ClickAsync();
        await Expect(elegido).ToHaveTextAsync("General");
        await Expect(destino.Locator("[data-pieza=ambito-falta-tipo]")).ToContainTextAsync("Si no lo tiene, no podrá subirlo");
        await Expect(especifico).ToHaveCountAsync(0);

        // Al elegir un tipo del catálogo desaparece la elección específica. No modificamos la plantilla compartida.
        await centro.ClickAsync();
        await Expect(elegido).ToHaveTextAsync("Solo para este Centro");
        await Expect(especifico).ToBeVisibleAsync();
        await catalogo.Locator("#cfg-elegir").ClickAsync();
        await buscar.FillAsync(Altura);
        var tipo = catalogo.GetByRole(AriaRole.Option);
        await Expect(tipo).ToHaveCountAsync(1);
        await Expect(tipo).ToContainTextAsync(Altura);
        await tipo.ClickAsync();
        await Expect(catalogo.Locator("#cfg-elegir")).ToContainTextAsync(Altura);
        await Expect(destino).ToContainTextAsync("Sirve también para sus otros Clientes");
        await Expect(grupo).ToHaveCountAsync(0);
        await Expect(especifico).ToHaveCountAsync(0);
        await Expect(guardar).ToBeEnabledAsync();
    }

    [Fact]
    public async Task El_Tenant_TEC_distingue_la_entrega_de_EPI_especifica_del_certificado_general_del_mismo_Trabajador()
    {
        await using var contexto = await fixture.Browser.NewContextAsync();
        var pagina = await EntrarAsync(contexto, EmailUsuarioMoncayo);
        var especifico = pagina.Locator("[data-destino-especifico]");
        var general = pagina.Locator("[data-destino-general]");

        await GestionarAsync("Entrega de EPI");
        await Expect(especifico).ToHaveTextAsync($"Documento específico para Logística Delta Sur S.A. (Inbound demo), solo en el centro {CentroZaragoza}.");
        await Expect(general).ToHaveCountAsync(0);

        await GestionarAsync("Certificado de aptitud médica");
        await Expect(general).ToHaveTextAsync($"Subes un documento general para la solicitud de Centros Delta Sur S.A. en {CentroZaragoza}. También podrán leerlo otros Clientes autorizados que lo pidan.");
        await Expect(especifico).ToHaveCountAsync(0);

        async Task GestionarAsync(string tipo)
        {
            var id = await RequerimientoDeJavierAsync(pagina, tipo);
            await pagina.Locator($"[data-requerimiento='{id}'] td:not([data-celda]) button").ClickAsync();
            await Expect(pagina).ToHaveURLAsync($"{fixture.BaseUrl}/inbound/requerimientos?gestionar={id}");
            var gestion = pagina.Locator("[data-listado-refrescable]");
            await Expect(gestion).ToContainTextAsync(tipo);
            await Expect(gestion).ToContainTextAsync(Javier);
            await Expect(pagina.Locator("[data-subir-gestion]")).ToBeDisabledAsync();
        }
    }

    private async Task<Guid> RequerimientoDeJavierAsync(IPage pagina, string tipo)
    {
        await AbrirAsync(pagina, "requerimientos");
        var todos = pagina.Locator("[role=tab][id$='-tab-todos']");
        await todos.ClickAsync();
        await Expect(todos).ToHaveAttributeAsync("aria-selected", "true");

        // El filtro busca por tipo o por Trabajador. Cruzamos ambas consultas por identificador.
        // Solo cuenta el panel activo: al cambiar de pestaña, .pestanas-eco guarda un momento una copia inerte del anterior.
        var panel = pagina.Locator(".pestanas-panel");
        var filtro = panel.Locator("[data-filtro-pantalla]");
        var barra = panel.Locator("section:has([data-filtro-pantalla])");
        await filtro.FillAsync(tipo);
        await Expect(barra).ToContainTextAsync(tipo);
        var ids = await panel.Locator("[data-requerimiento]").EvaluateAllAsync<string[]>(
            "filas => filas.map(fila => fila.dataset.requerimiento)");
        Assert.NotEmpty(ids);
        await filtro.FillAsync(Javier);
        await Expect(barra).ToContainTextAsync(Javier);
        var fila = panel.Locator(string.Join(",", ids.Select(id => $"[data-requerimiento='{Guid.Parse(id)}']")));
        await Expect(fila).ToHaveCountAsync(1);
        await Expect(fila.Locator("[data-celda=documento] button")).ToHaveTextAsync(tipo);
        await Expect(fila.Locator("[data-celda=de-quien]")).ToContainTextAsync(Javier);
        await Expect(fila.Locator("[data-celda=cliente-centro]")).ToContainTextAsync(CentroZaragoza);
        return Guid.Parse(await fila.GetAttributeAsync("data-requerimiento")
            ?? throw new InvalidOperationException("Falta el identificador del requerimiento."));
    }
}
