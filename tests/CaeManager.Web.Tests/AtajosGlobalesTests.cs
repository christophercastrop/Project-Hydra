using Bunit;
using Bunit.TestDoubles;
using CaeManager.Application.Common;
using CaeManager.Infrastructure.Identity;
using CaeManager.Web.Features.AtajosGlobales;
using CaeManager.Web.Features.AtajosGlobales.Recursos;
using FluentAssertions;
using MediatR;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Localization;

namespace CaeManager.Web.Tests;

/// <summary>
/// Fase D ("Atajos globales tipo Linear"): la parte de JS interop
/// (atajos-globales.js) queda fuera — JSInterop.Mode = Loose deja pasar la
/// importación del módulo sin exigir que el test la configure a mano; lo
/// que se prueba aquí es la lógica de C# que reciben los métodos
/// [JSInvokable] cuando el JS ya decidió qué tecla se pulsó.
/// </summary>
public class AtajosGlobalesTests : BunitContext
{
    public AtajosGlobalesTests()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        Services.AddLocalization();
    }

    [Fact]
    public async Task IrA_navega_al_destino_de_la_letra()
    {
        var cut = Render<AtajosGlobales>();
        var navegacion = Services.GetRequiredService<NavigationManager>();

        await cut.InvokeAsync(() => cut.Instance.IrA("b"));

        navegacion.Uri.Should().EndWith("/bandeja");
    }

    [Fact]
    public async Task IrA_con_una_letra_sin_destino_no_navega()
    {
        var cut = Render<AtajosGlobales>();
        var navegacion = Services.GetRequiredService<NavigationManager>();
        var uriOriginal = navegacion.Uri;

        await cut.InvokeAsync(() => cut.Instance.IrA("z"));

        navegacion.Uri.Should().Be(uriOriginal);
    }

    /// <summary>
    /// HO-006-01 (REC-006): "p" → proyectos y "i" → incidencias son las dos
    /// únicas de las siete áreas nuevas con letra directa (criterio
    /// declarado en <see cref="CatalogoAtajos.DestinosNavegacion"/> — las
    /// otras cinco solo se alcanzan por la paleta). Esto prueba el lado C#
    /// del atajo; no prueba que el teclado real llegue a dispararlo — eso
    /// depende de que 'p'/'i' estén también en el TECLAS_DESTINO de
    /// atajos-globales.js, comprobado aparte en
    /// <see cref="CatalogoAtajosSincronizadoConJsTests"/> precisamente
    /// porque este test, al llamar a IrA() directamente, pasaría igual con
    /// el atajo desconectado del JS.
    /// </summary>
    [Theory]
    [InlineData("p", "/proyectos")]
    [InlineData("i", "/incidencias")]
    [InlineData("v", "/visitas")]
    [InlineData("m", "/mi-trabajo")]
    public async Task IrA_navega_a_las_dos_areas_nuevas_con_letra_directa(string tecla, string rutaEsperada)
    {
        var cut = Render<AtajosGlobales>();
        var navegacion = Services.GetRequiredService<NavigationManager>();

        await cut.InvokeAsync(() => cut.Instance.IrA(tecla));

        navegacion.Uri.Should().EndWith(rutaEsperada);
    }

    /// <summary>
    /// § 7.2 del handoff: "un atajo que no se anuncia no existe" — la chuleta
    /// ("?") debe listar "g p" y "g i", comprobado por prueba y no por
    /// inspección del código.
    /// </summary>
    [Fact]
    public async Task AlternarAyuda_lista_los_atajos_directos_de_las_areas_nuevas()
    {
        var cut = Render<AtajosGlobales>();

        await cut.InvokeAsync(cut.Instance.AlternarAyuda);

        cut.Markup.Should().Contain("g p").And.Contain("Ir a Proyectos");
        cut.Markup.Should().Contain("g i").And.Contain("Ir a Incidencias");
        cut.Markup.Should().Contain("g v").And.Contain("Ir a Visitas");
        cut.Markup.Should().Contain("g m").And.Contain("Ir a Mi trabajo");
    }

    /// <summary>
    /// El catálogo guarda la clave de cada descripción, no el texto: una clave
    /// sin entrada en <c>TextosAtajosGlobales</c> se pintaría tal cual
    /// («IrAProyectos») sin que nada fallara. Por eso se recorre el catálogo
    /// entero contra el localizador, y no solo los atajos que el test pinta.
    /// </summary>
    [Fact]
    public void Cada_atajo_del_catalogo_tiene_su_texto_en_los_recursos()
    {
        var textos = Services.GetRequiredService<IStringLocalizer<TextosAtajosGlobales>>();

        var sinTexto = CatalogoAtajos.Navegacion
            .Concat(CatalogoAtajos.Acciones)
            .Concat(CatalogoAtajos.Lista)
            .Concat(CatalogoAtajos.Ficha)
            .Where(a => textos[a.ClaveDescripcion].ResourceNotFound)
            .Select(a => a.ClaveDescripcion);

        sinTexto.Should().BeEmpty();
    }

    /// <summary>La chuleta anuncia la «f» de las listas (rediseño de listados, fase 1) con su texto.</summary>
    [Fact]
    public async Task La_chuleta_anuncia_f_para_ir_al_filtro_de_la_pantalla()
    {
        var cut = Render<AtajosGlobales>();

        await cut.InvokeAsync(cut.Instance.AlternarAyuda);

        cut.Markup.Should().Contain("Ir al filtro de esta pantalla");
        CatalogoAtajos.Lista.Should().Contain(a => a.Tecla == "f" && a.ClaveDescripcion == "ListaFiltrarPantalla");
    }

    [Fact]
    public async Task AlternarAyuda_pinta_los_textos_y_no_las_claves()
    {
        var cut = Render<AtajosGlobales>();

        await cut.InvokeAsync(cut.Instance.AlternarAyuda);

        // Las claves que el .razor pide a mano no pasan por el catálogo: cada
        // una se comprueba aquí por su texto, o una clave mal escrita se
        // pintaría tal cual sin poner nada en rojo.
        cut.Find("h2").TextContent.Should().Be("Atajos de teclado");
        cut.FindAll("h3").Select(h => h.TextContent).Should().Equal(
            "Navegación", "Acciones", "Dentro de una lista", "Dentro de una ficha", "Letras sobre los controles (KeyTips)", "Sobre una fecha");
        cut.FindAll("kbd").Select(k => k.TextContent).Should().Contain(["Clic", "Alt/Option + clic"]);
        cut.Markup.Should().Contain("Copiar vencimiento")
            .And.Contain("Copiar emisión, cuando esté disponible")
            .And.Contain("Marcar/desmarcar la fila enfocada");
        cut.Markup.Should().NotContain("SeccionLista").And.NotContain("ListaMarcarFila");
    }

    /// <summary>La chuleta anuncia los atajos de las fichas 360 con su texto, no con la clave.</summary>
    [Fact]
    public async Task La_chuleta_anuncia_los_atajos_de_ficha()
    {
        var cut = Render<AtajosGlobales>();

        await cut.InvokeAsync(cut.Instance.AlternarAyuda);

        cut.FindAll("kbd").Select(k => k.TextContent).Should().Contain("1 – 9");
        cut.Markup.Should().Contain("Cambiar de pestaña")
            .And.Contain("Pulsar el botón de la fila enfocada")
            .And.Contain("Ir al buscador de la lista")
            .And.NotContain("SeccionFicha").And.NotContain("FichaCambiarPestana");
    }

    private void PrepararCreacion(string rol = Roles.GestorCae)
    {
        this.ConRolDeEscritura(rol);
        Services.AddSingleton<IMediator>(new BuscadorGlobalExportarTrabajadoresEstado4aTests.MediatorFalso([]));
        Services.AddSingleton<ITenantActual>(new TenantActualDePaletaFalso());
    }

    [Theory]
    [InlineData(Roles.GestorCae, true)]
    [InlineData(Roles.Consulta, false)]
    public async Task CrearAqui_y_la_ayuda_exigen_escritura_en_la_lista(string rol, bool crea)
    {
        PrepararCreacion(rol);
        var navegacion = Services.GetRequiredService<NavigationManager>();
        navegacion.NavigateTo("clientes");
        var cut = Render<AtajosGlobales>();

        await cut.InvokeAsync(cut.Instance.AlternarAyuda);
        cut.FindAll("kbd").Any(k => k.TextContent == "n").Should().Be(crea);
        await cut.InvokeAsync(cut.Instance.AlternarAyuda);
        await cut.InvokeAsync(cut.Instance.CrearAqui);

        navegacion.Uri.Should().EndWith(crea ? "/clientes?accion=crear" : "/clientes");
    }

    [Fact]
    public async Task CrearAqui_no_hace_nada_fuera_de_una_pagina_con_creacion_rapida()
    {
        PrepararCreacion();
        var navegacion = Services.GetRequiredService<NavigationManager>();
        navegacion.NavigateTo("dashboard-ejecutivo");
        var cut = Render<AtajosGlobales>();
        var uriOriginal = navegacion.Uri;

        await cut.Instance.CrearAqui();

        navegacion.Uri.Should().Be(uriOriginal);
    }

    /// <summary>
    /// I-1 (AUDITORIA-USUARIO-AVANZADO-POST-GEN2-2026-09-16): "n" comparaba
    /// solo el primer segmento de la ruta, así que dentro de un flujo propio
    /// anidado bajo una base con creación rápida sacaba al usuario de él
    /// (Alta Cliente y Detección Trabajadores, confirmados con efecto real) o
    /// abría un alta sin relación con la ficha abierta (los 360). Las rutas de
    /// esta teoría son las ocho enumeradas por la auditoría.
    /// </summary>
    [Theory]
    [InlineData("clientes/alta-guiada")]
    [InlineData("clientes/11111111-1111-1111-1111-111111111111/lectura-ia")]
    [InlineData("empresas/11111111-1111-1111-1111-111111111111/deteccion-trabajadores")]
    [InlineData("centros/11111111-1111-1111-1111-111111111111")]
    [InlineData("trabajadores/11111111-1111-1111-1111-111111111111")]
    [InlineData("documentos/revision-ia")]
    [InlineData("documentos/subida-masiva")]
    [InlineData("documentos/importar")]
    public async Task CrearAqui_no_hace_nada_en_una_subruta_de_una_base_con_creacion_rapida(string ruta)
    {
        PrepararCreacion();
        var navegacion = Services.GetRequiredService<NavigationManager>();
        navegacion.NavigateTo(ruta);
        var cut = Render<AtajosGlobales>();
        var uriOriginal = navegacion.Uri;

        await cut.Instance.CrearAqui();

        navegacion.Uri.Should().Be(uriOriginal);
    }

    /// <summary>
    /// La otra mitad del contrato de I-1: sobre la lista misma "n" sigue
    /// disparando, también con filtros en la URL o con barra final — si este
    /// caso no estuviera, un <c>CrearAqui</c> que no hiciera nunca nada
    /// pasaría la teoría de arriba entera.
    /// </summary>
    [Theory]
    [InlineData("clientes", "/clientes?accion=crear")]
    [InlineData("empresas/", "/empresas?accion=crear")]
    [InlineData("centros?q=nave&estado=Activo", "/centros?accion=crear")]
    [InlineData("trabajadores", "/trabajadores?accion=crear")]
    [InlineData("documentos", "/documentos?accion=crear")]
    public async Task CrearAqui_navega_sin_forzar_la_recarga_sobre_la_base_exacta(string ruta, string esperado)
    {
        PrepararCreacion();
        var navegacion = Services.GetRequiredService<BunitNavigationManager>();
        navegacion.NavigateTo(ruta);
        var cut = Render<AtajosGlobales>();

        await cut.Instance.CrearAqui();

        navegacion.Uri.Should().EndWith(esperado);
        navegacion.History.First().Options.ForceLoad.Should().BeFalse();
    }

    [Fact]
    public async Task AlternarAyuda_muestra_y_oculta_el_chuleta()
    {
        var cut = Render<AtajosGlobales>();
        cut.Markup.Should().NotContain("Atajos de teclado");

        await cut.InvokeAsync(cut.Instance.AlternarAyuda);
        cut.Markup.Should().Contain("Atajos de teclado");

        await cut.InvokeAsync(cut.Instance.AlternarAyuda);
        cut.Markup.Should().NotContain("Atajos de teclado");
    }

    /// <summary>
    /// KeyTips: el islote registra el módulo con sus ocho textos ya localizados. Un texto que
    /// falte en los recursos llegaría al navegador como su clave («KeyTipsTeclaSubir») y se
    /// pintaría tal cual en la barra.
    /// </summary>
    [Fact]
    public void El_islote_registra_KeyTips_con_todos_sus_textos_localizados()
    {
        var modulo = JSInterop.SetupModule("./js/keytips.js");
        modulo.Mode = JSRuntimeMode.Loose;

        Render<AtajosGlobales>();

        var registro = modulo.Invocations["registrarKeyTips"].Should().ContainSingle().Subject;
        var textos = System.Text.Json.JsonSerializer.SerializeToElement(registro.Arguments.Single());
        string[] esperados = ["raiz", "nivel", "subir", "salir", "teclaSubir", "teclaSalir", "encendido", "apagado"];
        textos.EnumerateObject().Select(t => t.Name).Should().BeEquivalentTo(esperados,
            "keytips.js lee exactamente estos nombres de su objeto de textos");
        foreach (var texto in textos.EnumerateObject())
        {
            texto.Value.GetString().Should().NotBeNullOrWhiteSpace($"falta el texto «{texto.Name}»");
            texto.Value.GetString().Should().NotMatchRegex(@"^KeyTips\w+$", $"«{texto.Name}» llega como clave, no como texto");
        }
        textos.GetProperty("teclaSubir").GetString().Should().Be("Retroceso");
    }

    /// <summary>Alternativa sin teclado: el botón de la chuleta la cierra y enciende el modo.</summary>
    [Fact]
    public async Task El_boton_de_la_chuleta_enciende_KeyTips_y_la_cierra()
    {
        var modulo = JSInterop.SetupModule("./js/keytips.js");
        modulo.Mode = JSRuntimeMode.Loose;
        var cut = Render<AtajosGlobales>();
        await cut.InvokeAsync(cut.Instance.AlternarAyuda);
        modulo.Invocations["encenderKeyTips"].Should().BeEmpty("abrir la chuleta no enciende nada");

        await cut.FindAll("button").Single(b => b.TextContent.Trim() == "Mostrar las letras ahora").ClickAsync(new Microsoft.AspNetCore.Components.Web.MouseEventArgs());

        modulo.Invocations["encenderKeyTips"].Should().ContainSingle();
        cut.Markup.Should().NotContain("Atajos de teclado", "las letras se pintan sobre la pantalla, no sobre la chuleta");
    }
}

