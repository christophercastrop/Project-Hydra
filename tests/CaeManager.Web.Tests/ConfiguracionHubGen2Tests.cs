using System.Text.RegularExpressions;
using AngleSharp.Dom;
using Bunit;
using CaeManager.Application.Clientes.Queries.ObtenerClientesParaSelector;
using CaeManager.Application.Configuracion;
using CaeManager.Application.Configuracion.Queries;
using CaeManager.Application.Configuracion.Queries.ObtenerEstadoAutomatizaciones;
using CaeManager.Application.Tenants.Queries.EsAdministradorPlataforma;
using CaeManager.Infrastructure.VigilanciaNormativa;
using CaeManager.Web.Components.DesignSystem;
using CaeManager.Web.Features.Configuracion.Pages;
using FluentAssertions;
using MediatR;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace CaeManager.Web.Tests;

/// <summary>
/// Hub de Configuración (<c>/configuracion/{entrada?}</c>) contra su mockup
/// Gen 2 («Configuracion TALVEG.dc.html»).
///
/// <para>
/// <b>Qué observa.</b> El marco del hub: una sola
/// cabecera con un solo h1; la navegación agrupada tal como la declara el
/// catálogo (diecisiete entradas, cinco listas nombradas por su grupo, sin
/// Delegaciones ni Estado comercial); qué entrada lleva
/// <c>aria-current="page"</c> y que se mueve con la ruta; el nombre accesible
/// de cada entrada y de las migas (lo que queda fuera de <c>aria-hidden</c>);
/// que el hub pone título solo a los paneles que no traen el suyo; y el
/// destino del enlace de salida («plataforma») por ruta y por query. También
/// comprueba el resultado del BOE que ve un Administrador de Tenant en Automatizaciones.
/// </para>
///
/// <para>
/// <b>Qué NO observa.</b> El aspecto (bUnit no evalúa CSS), la política
/// <c>[Authorize(Roles = Administrador)]</c> del hub ni la de las páginas
/// embebidas (bUnit no la aplica), ni el resto del comportamiento interno
/// de los paneles, que tiene sus propios tests.
/// </para>
/// </summary>
public class ConfiguracionHubGen2Tests : BunitContext
{
    public ConfiguracionHubGen2Tests()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        Services.AddLocalization();
    }

    private static readonly IReadOnlyList<ClienteSelectorDto> ClientesEmpresariales =
    [
        new(Guid.Parse("a1a1a1a1-0000-0000-0000-000000000001"), "Refrielectric S.L."),
        new(Guid.Parse("b2b2b2b2-0000-0000-0000-000000000002"), "Montajes Ebro S.A.")
    ];

    /// <summary>
    /// Catálogo esperado, en orden: grupo, nombre, descripción, destino. La
    /// descripción de «ia» es la corregida, no la del mockup («Qué se extrae y
    /// con qué umbral»): no existe ningún umbral.
    /// </summary>
    private static readonly (string Grupo, string Nombre, string Descripcion, string Ruta)[] CatalogoEsperado =
    [
        ("Mi cuenta", "Verificación en dos pasos", "Segundo factor de tu cuenta", "/cuenta/configurar-2fa"),
        ("Mi cuenta", "Mi firma", "Firma y sello personales", "/mi-firma"),
        // Orden del marco de Design (marco-talveg.js, DDL-083); «Organización» y «Administración de plataforma»
        // son extras de la aplicación que el marco no trae y van al final de su grupo.
        ("Plataforma y conexiones", "Claves API", "Acceso programático", "/configuracion/api"),
        ("Plataforma y conexiones", "Conexiones de integración", "M365, portales, webhooks", "/configuracion/integraciones"),
        ("Plataforma y conexiones", "Importar datos", "Cuadro de Control CAE (Excel)", "/configuracion/importar"),
        ("Plataforma y conexiones", "Organización", "Logo de la organización", "/configuracion/organizacion"),
        ("Plataforma y conexiones", "Claves de mi organización", "Ver y revocar", "/configuracion/api-organizacion"),
        ("Plataforma y conexiones", "Administración de plataforma", "Inicialización e identidad raíz", "/configuracion/plataforma"),
        ("Catálogos y datos", "Parámetros del sistema", "Umbrales del semáforo", "/configuracion/params"),
        ("Catálogos y datos", "Tipos de documento", "Catálogo y vigencias", "/configuracion/tipos"),
        ("Catálogos y datos", "Plantillas", "Documentos que se generan", "/plantillas"),
        ("Catálogos y datos", "Lectura IA por Cliente", "Restricción por tipo de documento", "/configuracion/ia"),
        ("Catálogos y datos", "Retención de datos", "Plazos de borrado", "/configuracion/retencion"),
        ("Comunicaciones", "Macros de respuesta", "Plantillas de comunicación", "/configuracion/macros"),
        ("Auditoría", "Auditoría", "Quién hizo qué y cuándo", "/configuracion/auditoria"),
        ("Auditoría", "Auditoría IA", "Lecturas y decisiones automáticas", "/configuracion/auditoria-ia"),
        ("Auditoría", "Automatizaciones", "Trabajos del sistema", "/configuracion/automatizaciones")
    ];

    // ---------------------------------------------------------------- dobles

    /// <summary>
    /// Responde al selector de Lectura IA, a la comprobación de Actor de Plataforma TALVEG
    /// y a Automatizaciones. Las demás lecturas quedan pendientes a propósito para
    /// que el panel conserve el estado de carga.
    /// </summary>
    private sealed class MediadorDelHub : IMediator
    {
        public List<object> Enviados { get; } = [];

        /// <summary>Respuesta a <see cref="EsAdministradorPlataformaQuery"/>: si quien mira es Actor de Plataforma TALVEG.</summary>
        public bool EsAdministradorPlataforma { get; init; }

        public IReadOnlyList<AutomatizacionDto> Automatizaciones { get; set; } = [];

        public Task<TResponse> Send<TResponse>(IRequest<TResponse> request, CancellationToken cancellationToken = default)
        {
            Enviados.Add(request);
            return request switch
            {
                ObtenerClientesParaSelectorQuery => Task.FromResult((TResponse)(object)ClientesEmpresariales.ToList()),
                EsAdministradorPlataformaQuery => Task.FromResult((TResponse)(object)EsAdministradorPlataforma),
                ObtenerEstadoAutomatizacionesQuery => Task.FromResult((TResponse)(object)Automatizaciones),
                _ => new TaskCompletionSource<TResponse>().Task
            };
        }

        public Task Send<TRequest>(TRequest request, CancellationToken cancellationToken = default) where TRequest : IRequest =>
            throw new NotSupportedException("El hub no envía comandos en estos tests.");

        public Task<object?> Send(object request, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public IAsyncEnumerable<TResponse> CreateStream<TResponse>(IStreamRequest<TResponse> request, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public IAsyncEnumerable<object?> CreateStream(object request, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task Publish(object notification, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task Publish<TNotification>(TNotification notification, CancellationToken cancellationToken = default)
            where TNotification : INotification => Task.CompletedTask;
    }

    // ---------------------------------------------------------------- arnés

    private MediadorDelHub Registrar(
        bool esAdministradorPlataforma = false, bool conPermisoAccesosSensibles = false, bool porEncargo = false,
        bool pleno = false, CaeManager.Application.Common.PapelActivo papel = CaeManager.Application.Common.PapelActivo.SinPapel)
    {
        var mediador = new MediadorDelHub { EsAdministradorPlataforma = esAdministradorPlataforma };
        var autorizacion = AddAuthorization();
        autorizacion.SetAuthorized("administrador@tenant.test");
        autorizacion.SetRoles(CaeManager.Infrastructure.Identity.Roles.Administrador);
        // Quien administra por Encargo de administración lleva el rol elevado Y el claim del encargo.
        // Con encargo pleno (decisión de Chris, 2026-10-15) lleva además el claim del pleno.
        var encargo = Guid.NewGuid().ToString();
        if (porEncargo && pleno)
            autorizacion.SetClaims(
                new System.Security.Claims.Claim(
                    CaeManager.Web.Services.RolEfectivoDelWorkspaceMiddleware.TipoClaimEncargoAdministracion, encargo),
                new System.Security.Claims.Claim(
                    CaeManager.Web.Services.RolEfectivoDelWorkspaceMiddleware.TipoClaimEncargoPleno, encargo));
        else if (porEncargo)
            autorizacion.SetClaims(new System.Security.Claims.Claim(
                CaeManager.Web.Services.RolEfectivoDelWorkspaceMiddleware.TipoClaimEncargoAdministracion, encargo));
        if (conPermisoAccesosSensibles)
            autorizacion.SetPolicies(CaeManager.Infrastructure.Identity.Policies.ConsultarAccesoDocumentosSensibles);
        Services.AddScoped<IMediator>(_ => mediador);
        Services.AddScoped<CaeManager.Application.Common.ICurrentUserService>(_ => new UsuarioDeVegaDePrueba(papel: papel));
        Services.AddScoped<ToastService>();
        Services.AddSingleton<ILogger<SeleccionarClienteLecturaIa>>(_ => NullLogger<SeleccionarClienteLecturaIa>.Instance);
        return mediador;
    }

    private IRenderedComponent<Configuracion> RenderizarHub(
        string? entrada, bool esAdministradorPlataforma = false, bool conPermisoAccesosSensibles = false,
        bool porEncargo = false, bool pleno = false, CaeManager.Application.Common.PapelActivo papel = CaeManager.Application.Common.PapelActivo.SinPapel)
    {
        Registrar(esAdministradorPlataforma, conPermisoAccesosSensibles, porEncargo, pleno, papel);
        return Render<Configuracion>(p => p.Add(x => x.EntradaRuta, entrada));
    }

    // ------------------------------------------- Encargo de administración (D-8)

    private static readonly string[] RutasExcluidasDelEncargo =
    [
        "/configuracion/api", "/configuracion/integraciones", "/configuracion/importar",
        "/configuracion/ia", "/configuracion/retencion", "/configuracion/auditoria", "/configuracion/auditoria-ia",
        "/configuracion/accesos-sensibles",
    ];

    [Fact]
    public void Quien_administra_por_encargo_no_ve_en_el_hub_las_entradas_que_el_encargo_no_abre()
    {
        var cut = RenderizarHub("plataforma", conPermisoAccesosSensibles: true, porEncargo: true);

        var rutas = Navegacion(cut).QuerySelectorAll("a").Select(a => a.GetAttribute("href")).ToList();

        rutas.Should().NotIntersectWith(RutasExcluidasDelEncargo);
        rutas.Should().Contain(
            ["/configuracion/tipos", "/configuracion/macros", "/configuracion/params",
             "/configuracion/automatizaciones"],
            "control positivo: lo que el encargo sí abre sigue en el hub");
    }

    [Fact]
    public void Un_Administrador_propio_con_el_mismo_permiso_si_ve_todas_esas_entradas()
    {
        var cut = RenderizarHub("plataforma", conPermisoAccesosSensibles: true);

        Navegacion(cut).QuerySelectorAll("a").Select(a => a.GetAttribute("href"))
            .Should().Contain(RutasExcluidasDelEncargo, "el filtro solo actúa sobre quien lleva el claim del encargo");
    }

    [Fact]
    public void Con_encargo_pleno_quien_administra_por_encargo_si_ve_todas_esas_entradas()
    {
        // Decisión de Chris, 2026-10-15: sin Administrador propio en el Tenant propietario, el
        // encargo es pleno y el hub no esconde nada.
        var cut = RenderizarHub("plataforma", conPermisoAccesosSensibles: true, porEncargo: true, pleno: true);

        Navegacion(cut).QuerySelectorAll("a").Select(a => a.GetAttribute("href"))
            .Should().Contain(RutasExcluidasDelEncargo, "con encargo pleno el filtro del encargo no actúa");
    }

    [Theory]
    [InlineData("api")]
    [InlineData("integraciones")]
    [InlineData("importar")]
    [InlineData("retencion")]
    [InlineData("auditoria")]
    [InlineData("auditoria-ia")]
    public void A_quien_administra_por_encargo_la_ruta_de_una_entrada_excluida_no_le_abre_su_panel(string entrada)
    {
        // El panel se embebe con DynamicComponent: ahí no hay [Authorize] que valga. La barrera es
        // que el hub no resuelva la entrada, igual que con una desconocida.
        var cut = RenderizarHub(entrada, porEncargo: true);

        Navegacion(cut).QuerySelector("[aria-current='page']")!.GetAttribute("href").Should().Be("/configuracion/params");
    }

    // ------------------------------------------- Papel (cierre de B-02b en las páginas de Outbound)

    private static readonly string[] RutasDePanelesDeOutbound = ["/configuracion/macros", "/configuracion/importar"];

    [Theory]
    [InlineData(CaeManager.Application.Common.PapelActivo.Inbound)]
    [InlineData(CaeManager.Application.Common.PapelActivo.OperacionQueYaNoAutoriza)]
    public void Con_un_papel_que_no_admite_Outbound_el_hub_no_lista_los_paneles_de_Outbound(
        CaeManager.Application.Common.PapelActivo papel)
    {
        var cut = RenderizarHub("plataforma", conPermisoAccesosSensibles: true, papel: papel);

        var rutas = Navegacion(cut).QuerySelectorAll("a").Select(a => a.GetAttribute("href")).ToList();

        rutas.Should().NotIntersectWith(RutasDePanelesDeOutbound,
            "Macros e Importación son páginas de Outbound y, embebidas con DynamicComponent, no pasan por su handler");
        rutas.Should().Contain(["/configuracion/tipos", "/configuracion/params"], "control positivo: el resto del hub sigue");
    }

    [Theory]
    [InlineData("macros", CaeManager.Application.Common.PapelActivo.Inbound)]
    [InlineData("importar", CaeManager.Application.Common.PapelActivo.Inbound)]
    [InlineData("macros", CaeManager.Application.Common.PapelActivo.OperacionQueYaNoAutoriza)]
    public void Con_un_papel_que_no_admite_Outbound_la_ruta_de_un_panel_de_Outbound_no_lo_abre(
        string entrada, CaeManager.Application.Common.PapelActivo papel)
    {
        var cut = RenderizarHub(entrada, conPermisoAccesosSensibles: true, papel: papel);

        Navegacion(cut).QuerySelector("[aria-current='page']")!.GetAttribute("href").Should().Be("/configuracion/params");
    }

    [Theory]
    [InlineData(CaeManager.Application.Common.PapelActivo.Outbound)]
    [InlineData(CaeManager.Application.Common.PapelActivo.TenantDeOrigen)]
    [InlineData(CaeManager.Application.Common.PapelActivo.SinPapel)]
    public void Con_un_papel_que_admite_Outbound_el_hub_si_lista_los_paneles_de_Outbound(
        CaeManager.Application.Common.PapelActivo papel)
    {
        var cut = RenderizarHub("plataforma", conPermisoAccesosSensibles: true, papel: papel);

        Navegacion(cut).QuerySelectorAll("a").Select(a => a.GetAttribute("href"))
            .Should().Contain(RutasDePanelesDeOutbound, "control positivo de los tests de arriba");
    }

    /// <summary>
    /// Usuarios y Roles salieron del hub (Design, 2026-10-17): viven en la sección Equipo. Un enlace guardado a
    /// <c>/configuracion/usuarios</c> o <c>/configuracion/roles</c> llega a su pantalla, que se autoriza por su
    /// cuenta; el hub no las embebe ni las lista.
    /// </summary>
    [Theory]
    [InlineData("usuarios", "/usuarios")]
    [InlineData("roles", "/roles")]
    public void Un_enlace_antiguo_a_Usuarios_o_Roles_dentro_del_hub_lleva_a_su_pantalla_de_Equipo(string entrada, string destino)
    {
        RenderizarHub(entrada);

        Services.GetRequiredService<NavigationManager>().Uri.Should().EndWith(destino);
    }

    /// <summary>
    /// Texto que llega a la tecnología de apoyo: el del nodo sin los subárboles
    /// marcados <c>aria-hidden="true"</c>, con los espacios normalizados.
    /// </summary>
    private static string TextoAccesible(INode nodo)
    {
        static string Recorrer(INode n) => n switch
        {
            IElement e when e.GetAttribute("aria-hidden") == "true" => " ",
            IElement e => string.Concat(e.ChildNodes.Select(Recorrer)),
            _ => " " + n.TextContent + " "
        };

        return Regex.Replace(Recorrer(nodo), @"\s+", " ").Trim();
    }

    private static IElement Navegacion(IRenderedComponent<Configuracion> cut) =>
        cut.Find("nav[aria-label='Secciones de configuración']");

    private static IElement Contenido(IRenderedComponent<Configuracion> cut) =>
        cut.Find(".contenido-configuracion");

    // ---------------------------------------------------------------- cabecera

    [Fact]
    public void La_cabecera_es_la_primitiva_con_Sistema_encima_y_un_solo_h1()
    {
        var cut = RenderizarHub("plataforma");

        var cabecera = cut.FindComponents<CabeceraPagina>().First().Instance;
        cabecera.Kicker.Should().Be("Sistema");
        cabecera.Titulo.Should().Be("Configuración");
        cabecera.Integrada.Should().BeFalse("la cabecera del hub es la de la página: h1");

        cut.FindAll("h1").Select(h => h.TextContent.Trim()).Should().Equal(["Configuración"]);
    }

    // ---------------------------------------------------------------- navegación

    [Fact]
    public void La_navegacion_agrupa_las_diecisiete_entradas_en_listas_nombradas_por_su_grupo()
    {
        var cut = RenderizarHub("plataforma");

        var leidas = new List<(string Grupo, string Nombre, string Descripcion, string Ruta)>();
        var listas = Navegacion(cut).QuerySelectorAll("ul");
        listas.Should().HaveCount(5, "un grupo del mockup, una lista");

        foreach (var lista in listas)
        {
            var idTitulo = lista.GetAttribute("aria-labelledby");
            idTitulo.Should().NotBeNullOrEmpty("sin nombre, el lector anuncia «lista» sin decir de qué grupo");
            var titulo = cut.Find($"#{idTitulo}");
            titulo.Closest("nav")?.GetAttribute("aria-label").Should().Be("Secciones de configuración",
                "el título que la nombra vive en la propia navegación");

            foreach (var enlace in lista.QuerySelectorAll("li > a"))
            {
                leidas.Add((titulo.TextContent.Trim(),
                    enlace.QuerySelector(".nombre-entrada-subnav")!.TextContent.Trim(),
                    enlace.QuerySelector(".descripcion-entrada-subnav")!.TextContent.Trim(),
                    enlace.GetAttribute("href")!));
            }
        }

        leidas.Should().Equal(CatalogoEsperado);
        leidas.Select(e => e.Nombre).Should().NotContain(["Delegaciones", "Estado comercial"],
            "su autoridad es de capacidad AdminPlataforma y viven en el grupo Plataforma del menú lateral");
        leidas.Select(e => e.Descripcion).Should().NotContain(d => d.Contains("umbral", StringComparison.OrdinalIgnoreCase)
            && !d.StartsWith("Umbrales del semáforo", StringComparison.Ordinal),
            "la Lectura IA no tiene umbral: la descripción corregida no puede volver al texto del mockup");
    }

    [Fact]
    public void Cada_entrada_es_un_enlace_que_el_teclado_alcanza_y_no_lleva_chip_de_iniciales()
    {
        var cut = RenderizarHub("plataforma");

        var enlaces = Navegacion(cut).QuerySelectorAll("a");
        enlaces.Should().HaveCount(17);

        foreach (var enlace in enlaces)
        {
            enlace.HasAttribute("href").Should().BeTrue("un enlace sin href no entra en el orden de tabulación");
            enlace.GetAttribute("tabindex").Should().BeNull("nadie saca una entrada del orden de tabulación");
            enlace.GetAttribute("role").Should().BeNull("sigue siendo un enlace: Intro abre, no una pestaña falsa");

            var nombre = enlace.QuerySelector(".nombre-entrada-subnav")!.TextContent.Trim();
            enlace.QuerySelector(".icono-entrada-subnav").Should().BeNull("el marco de Design no pinta chip de iniciales");
            TextoAccesible(enlace).Should().StartWith(nombre, "el nombre accesible empieza por la entrada");
        }
    }

    [Fact]
    public async Task Solo_la_entrada_vigente_lleva_aria_current_y_se_mueve_al_cambiar_la_ruta()
    {
        var cut = RenderizarHub("params");

        var actuales = Navegacion(cut).QuerySelectorAll("[aria-current]");
        actuales.Should().ContainSingle();
        actuales[0].GetAttribute("aria-current").Should().Be("page");
        actuales[0].GetAttribute("href").Should().Be("/configuracion/params");

        await cut.InvokeAsync(() => cut.Render(p => p.Add(x => x.EntradaRuta, "ia")));

        var tras = Navegacion(cut).QuerySelectorAll("[aria-current]");
        tras.Should().ContainSingle();
        tras[0].GetAttribute("href").Should().Be("/configuracion/ia");

        // El panel de Parámetros se retira y entra la página de Lectura IA.
        cut.WaitForAssertion(() =>
            Contenido(cut).QuerySelectorAll("a.item-seleccion-cliente").Should().HaveCount(2));
        cut.FindComponents<Features.Configuracion.Components.ParametrosSistemaPanel>().Should().BeEmpty();
        Contenido(cut).QuerySelectorAll("h2").Select(h => h.TextContent.Trim())
            .Should().Equal(["Lectura IA por Cliente"]);
    }

    [Fact]
    public void Las_migas_nombran_grupo_y_entrada_vigentes_y_callan_las_flechas()
    {
        var cut = RenderizarHub("ia");

        var migas = cut.Find(".migas-configuracion");
        TextoAccesible(migas).Should().Be("Configuración Catálogos y datos Lectura IA por Cliente");
        migas.TextContent.Should().Contain("→", "las flechas del mockup se ven");
    }

    // ---------------------------------------------------------------- contenido

    [Fact]
    public void Parametros_recibe_del_hub_su_titulo_y_una_entradilla_que_no_promete_una_pasada_nocturna()
    {
        var cut = RenderizarHub("params");

        var contenido = Contenido(cut);
        contenido.QuerySelectorAll("h2").Select(h => h.TextContent.Trim())
            .Should().Equal(["Parámetros del sistema"], "el panel no trae cabecera: sin la del hub, el contenido no tendría título");

        var entradilla = contenido.QuerySelector(".cabecera-pagina-descripcion")!.TextContent;
        entradilla.Should().NotContainEquivalentOf("nocturna", "el estado documental se calcula en vivo, no hay pasada nocturna");
        entradilla.Should().NotContainEquivalentOf("recalcula");
        entradilla.Should().Contain("jornada").And.Contain("IA",
            "el panel también contiene jornada, medición de tiempo y presupuesto de IA");

        cut.FindAll("h1").Should().ContainSingle();
    }

    [Fact]
    public void Una_pagina_integrable_trae_su_propio_h2_y_el_hub_no_le_pone_otro_encima()
    {
        var cut = RenderizarHub("ia");

        cut.WaitForAssertion(() =>
            Contenido(cut).QuerySelectorAll("a.item-seleccion-cliente").Should().HaveCount(2));

        Contenido(cut).QuerySelectorAll("h2").Select(h => h.TextContent.Trim())
            .Should().Equal(["Lectura IA por Cliente"]);
        cut.FindAll("h1").Select(h => h.TextContent.Trim()).Should().Equal(["Configuración"]);
    }

    [Fact]
    public void Una_entrada_desconocida_cae_en_Parametros_como_hasta_ahora()
    {
        var cut = RenderizarHub("no-existe");

        Navegacion(cut).QuerySelector("[aria-current=page]")!.GetAttribute("href").Should().Be("/configuracion/params");
        Contenido(cut).QuerySelector("h2")!.TextContent.Trim().Should().Be("Parámetros del sistema");
    }

    [Fact]
    public void El_parametro_entry_por_query_sigue_eligiendo_la_entrada()
    {
        Registrar();
        Services.GetRequiredService<NavigationManager>().NavigateTo("configuracion?entry=ia");

        var cut = Render<Configuracion>();

        Navegacion(cut).QuerySelector("[aria-current=page]")!.GetAttribute("href").Should().Be("/configuracion/ia");
    }

    [Fact]
    public void El_enlace_de_salida_por_query_tambien_redirige_a_su_ruta_literal()
    {
        Registrar();
        var navegacion = Services.GetRequiredService<NavigationManager>();
        navegacion.NavigateTo("configuracion?entry=plataforma");

        Render<Configuracion>();

        navegacion.Uri.Should().EndWith("/configuracion/plataforma");
    }

    // ---------------------------------------------------------------- orden del menú (plano de Plataforma)

    private static List<(string Nombre, string Descripcion, string Ruta)> PlataformaYConexiones(IRenderedComponent<Configuracion> cut)
    {
        var titulo = Navegacion(cut).QuerySelectorAll("[id]").Single(e => e.TextContent.Trim() == "Plataforma y conexiones");
        return Navegacion(cut).QuerySelector($"ul[aria-labelledby='{titulo.Id}']")!.QuerySelectorAll("li > a")
            .Select(a => (a.QuerySelector(".nombre-entrada-subnav")!.TextContent.Trim(),
                a.QuerySelector(".descripcion-entrada-subnav")!.TextContent.Trim(),
                a.GetAttribute("href")!))
            .ToList();
    }

    /// <summary>
    /// FS-26: el registro de accesos a documentos sensibles solo se abría tecleando la
    /// URL. Aparece en Auditoría para quien tiene el permiso granular, con la misma
    /// política que la pantalla; sin él, ni la entrada ni el parámetro entry llevan a ella.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void La_entrada_de_accesos_a_documentos_sensibles_solo_existe_con_el_permiso(bool conPermiso)
    {
        var cut = RenderizarHub("plataforma", conPermisoAccesosSensibles: conPermiso);

        var titulo = Navegacion(cut).QuerySelectorAll("[id]").Single(e => e.TextContent.Trim() == "Auditoría");
        var rutas = Navegacion(cut).QuerySelector($"ul[aria-labelledby='{titulo.Id}']")!.QuerySelectorAll("li > a")
            .Select(a => a.GetAttribute("href")).ToList();

        rutas.Should().Contain("/configuracion/auditoria", "control positivo: el grupo se pintó");
        rutas.Contains("/configuracion/accesos-sensibles").Should().Be(conPermiso);
        Navegacion(cut).QuerySelectorAll("a").Should().HaveCount(conPermiso ? 18 : 17);
    }

    [Fact]
    public void Sin_el_permiso_el_parametro_entry_no_abre_los_accesos_a_documentos_sensibles()
    {
        var cut = RenderizarHub("accesos-sensibles", conPermisoAccesosSensibles: false);

        Contenido(cut).TextContent.Should().NotContain("Accesos a documentos sensibles");
        Navegacion(cut).QuerySelector("[aria-current='page']")!.GetAttribute("href").Should().Be("/configuracion/params",
            "una entrada que no existe para quien mira cae en Parámetros, como cualquier desconocida");
    }

    [Fact]
    public void Un_Administrador_de_Tenant_no_ve_la_entrada_Orden_del_menu()
    {
        var cut = RenderizarHub("plataforma", esAdministradorPlataforma: false);

        Navegacion(cut).QuerySelectorAll("a").Should().HaveCount(17);
        PlataformaYConexiones(cut).Select(e => e.Ruta).Should().NotContain("/configuracion/orden-menu",
            "un Administrador de Tenant no ordena el menú global: la entrada ni existe para él");
    }

    [Theory]
    [InlineData("fallo-procesamiento-boe")]
    [InlineData("La consulta del sumario lanzó una excepción.")]
    public void Un_Administrador_de_Tenant_ve_el_fallo_del_BOE_sin_el_diagnostico_de_plataforma(string diagnostico)
    {
        var mediador = Registrar(esAdministradorPlataforma: false);
        Services.Configure<VigilanciaNormativaBoeOptions>(opciones => opciones.Activa = true);
        mediador.Automatizaciones =
        [
            new(CatalogoAutomatizaciones.VigilanciaNormativaBoe, "Vigilancia normativa BOE", "desc",
                Conmutable: false, Activo: true, UltimaEjecucionUtc: DateTime.UtcNow,
                UltimoResultadoExitoso: false, UltimoMensajeError: diagnostico)
        ];

        var cut = Render<Configuracion>(p => p.Add(x => x.EntradaRuta, "automatizaciones"));

        cut.Markup.Should().NotContain(diagnostico);
        cut.Find(".celda-resultado").TextContent.Trim().Should().Be("Fallida");
    }

    [Fact]
    public void El_Actor_de_Plataforma_TALVEG_ve_la_entrada_Orden_del_menu_tras_Importar_datos_en_Plataforma_y_conexiones()
    {
        var cut = RenderizarHub("plataforma", esAdministradorPlataforma: true);

        Navegacion(cut).QuerySelectorAll("a").Should().HaveCount(18);
        // Orden del marco de Design: Claves API, Conexiones, Importar datos y Orden del menú; los extras van detrás.
        PlataformaYConexiones(cut)[3].Should().Be(
            ("Orden del menú", "Solo Actor de Plataforma", "/configuracion/orden-menu"));
    }

    [Fact]
    public void Un_Administrador_de_Tenant_no_llega_al_orden_del_menu_por_el_parametro_entry()
    {
        Registrar(esAdministradorPlataforma: false);
        var navegacion = Services.GetRequiredService<NavigationManager>();
        navegacion.NavigateTo("configuracion?entry=orden-menu");

        var cut = Render<Configuracion>();

        navegacion.Uri.Should().NotEndWith("/configuracion/orden-menu",
            "sin la entrada, «orden-menu» es un id desconocido y cae en la entrada por defecto");
        Navegacion(cut).QuerySelector("[aria-current=page]")!.GetAttribute("href").Should().Be("/configuracion/params");
    }

    [Fact]
    public void Al_Actor_de_Plataforma_el_parametro_entry_le_lleva_a_la_ruta_literal_del_orden_del_menu()
    {
        Registrar(esAdministradorPlataforma: true);
        var navegacion = Services.GetRequiredService<NavigationManager>();
        navegacion.NavigateTo("configuracion?entry=orden-menu");

        Render<Configuracion>();

        navegacion.Uri.Should().EndWith("/configuracion/orden-menu");
    }

    [Fact]
    public void El_enlace_de_salida_dice_que_tiene_pantalla_propia_y_ofrece_ir_en_vez_de_prometerla()
    {
        var cut = RenderizarHub("plataforma");

        var contenido = Contenido(cut);
        contenido.TextContent.Should().NotContainEquivalentOf("pendiente de especificación",
            "/configuracion/plataforma existe: decir que está pendiente es falso");
        contenido.QuerySelector("a[href='/configuracion/plataforma']")!.TextContent.Trim()
            .Should().Be("Ir a Administración de plataforma");
    }
}
