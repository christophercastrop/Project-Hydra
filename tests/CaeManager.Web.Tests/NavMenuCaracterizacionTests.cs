using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;
using AngleSharp.Dom;
using Bunit;
using CaeManager.Application.Common;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.ContratosAcceso.Queries.ContarAsignacionesPendientes;
using CaeManager.Application.Operaciones.IncorporacionCartera.Queries;
using CaeManager.Application.Plataforma.OrdenMenu;
using CaeManager.Application.Tenants.Queries.EsAdministradorPlataforma;
using CaeManager.Application.Tenants.Queries.ObtenerClientesAutorizados;
using CaeManager.Application.Tenants.Queries.ObtenerPerfilVocabularioActual;
using CaeManager.Application.Tenants.Queries.UsaRotulosPrimeraPersona;
using CaeManager.Application.VistaDemo;
using CaeManager.Domain.Tenants;
using CaeManager.Infrastructure.Comunicaciones;
using CaeManager.Infrastructure.Identity;
using CaeManager.Web.Components.DesignSystem;
using CaeManager.Web.Components.Layout;
using CaeManager.Web.Features.Inbound.ContratosAcceso.Servicios;
using FluentAssertions;
using MediatR;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace CaeManager.Web.Tests;

/// <summary>
/// Caracterización del menú lateral (<see cref="NavMenu"/>): para cada rol, lente de demo
/// (<see cref="VistaDemo"/>), función activable (Comunicaciones) y capacidad de plataforma,
/// fija QUÉ enlaces ve el usuario, EN QUÉ ORDEN, bajo qué grupo, con qué ruta, icono, rótulo y
/// coincidencia de ruta, y qué grupos nacen abiertos. La referencia
/// (<see cref="NavMenuCaracterizacionEsperado"/>) se capturó del marcado escrito a mano antes de
/// convertir el menú en catálogo; el catálogo tiene que reproducirla línea a línea.
///
/// <para>
/// La coincidencia de ruta (<c>NavLinkMatch.All</c> frente a prefijo) no deja rastro en el
/// marcado salvo por la clase <c>active</c>, así que el menú se pinta con la navegación en
/// <c>/empresas</c>: un Dashboard (<c>href=""</c>) con prefijo se marcaría activo en todas las
/// páginas. Los iconos se identifican renderizando <see cref="Icono"/> con cada nombre conocido
/// y comparando el SVG; uno irreconocible se escribe como <c>?</c> y rompe la comparación.
/// </para>
/// </summary>
public class NavMenuCaracterizacionTests
{
    private static readonly string[] Roles_ =
    [
        Roles.Administrador, Roles.DireccionCae, Roles.CoordinadorCae, Roles.GestorCae, Roles.Consulta,
        Roles.Cliente, "(sin rol)",
    ];

    private static readonly VistaDemo?[] Vistas = [null, VistaDemo.Direccion, VistaDemo.CoordinadorCae, VistaDemo.GestorCae];

    private static readonly string[] NombresIcono =
    [
        "dashboard", "clientes", "empresas", "centros", "subcontratas", "trabajadores", "vehiculos", "documentos", "tijeras",
        "asignaciones", "proyectos", "visitas", "alertas", "calendario", "reportes", "configuracion", "usuarios",
        "seguridad", "chat", "cartera", "evaluaciones", "incidencias", "plantilla", "chevron", "plataforma",
        "inicio", "ejecutivo", "tendencia", "ia", "solicitud", "mi-trabajo", "facturacion", "conectar", "delegacion", "etiqueta", "equipo", "auditoria", "importar",
    ];

    public sealed record Combinacion(
        string Rol, VistaDemo? Vista, bool Comunicaciones, bool AdminPlataforma,
        PerfilVocabularioTenant Perfil, int Tenants, bool OtroTenant = false)
    {
        public override string ToString() =>
            $"{Rol}|vista={(Vista?.ToString() ?? "-")}|com={(Comunicaciones ? 1 : 0)}|plat={(AdminPlataforma ? 1 : 0)}" +
            $"|perfil={Perfil}|tenants={Tenants}" + (OtroTenant ? "|otroTenant=1" : "");
    }

    /// <summary>
    /// Producto cruzado completo de rol × lente × Comunicaciones × capacidad de plataforma, más
    /// las dos dimensiones que solo cambian un rótulo o una ruta (perfil de vocabulario y número
    /// de Tenants autorizados) probadas para cada rol con el resto por defecto.
    /// </summary>
    public static IEnumerable<Combinacion> Combinaciones()
    {
        foreach (var rol in Roles_)
            foreach (var vista in Vistas)
                foreach (var com in new[] { false, true })
                    foreach (var plat in new[] { false, true })
                        yield return new Combinacion(rol, vista, com, plat, PerfilVocabularioTenant.Consultora, 1);

        foreach (var rol in Roles_)
        {
            yield return new Combinacion(rol, null, true, false, PerfilVocabularioTenant.ClienteDirecto, 1);
            yield return new Combinacion(rol, null, true, false, PerfilVocabularioTenant.Consultora, 2);
        }
    }

    [Fact]
    public void Cada_combinacion_ve_los_mismos_enlaces_en_el_mismo_orden_que_el_menu_escrito_a_mano()
    {
        var iconos = CatalogoDeIconos();
        var real = string.Join('\n', Combinaciones().Select(c => $"{c} => {(Describir(c, iconos) is { Length: > 0 } d ? d : "(ningún enlace)")}"));

        var esperado = NavMenuCaracterizacionEsperado.Texto.Replace("\r\n", "\n").Trim();
        if (real != esperado)
        {
            var ruta = Path.Combine(Path.GetTempPath(), "navmenu-caracterizacion.real.txt");
            File.WriteAllText(ruta, real);
            var diferencias = real.Split('\n').Zip(esperado.Split('\n'))
                .Where(p => p.First != p.Second)
                .Take(3)
                .Select(p => $"real:     {p.First}\nesperado: {p.Second}");
            Assert.Fail($"El menú cambió respecto de la caracterización (salida completa en {ruta}). " +
                        $"Líneas reales {real.Split('\n').Length}, esperadas {esperado.Split('\n').Length}.\n" +
                        string.Join("\n\n", diferencias));
        }
    }

    /// <summary>
    /// Control positivo del propio instrumento: si la extracción no viera los enlaces (selector
    /// equivocado, iconos sin reconocer), la comparación podría casar dos salidas vacías.
    /// </summary>
    [Fact]
    public void El_instrumento_ve_enlaces_e_iconos_reales()
    {
        var iconos = CatalogoDeIconos();
        iconos.Should().HaveCount(NombresIcono.Length, "cada icono del menú tiene un SVG distinto");

        var administrador = Describir(
            new Combinacion(Roles.Administrador, null, true, true, PerfilVocabularioTenant.Consultora, 1), iconos);
        administrador.Should().Contain("inicio<nav-grupo-detalle nav-grupo-plano|>[\"\"@inicio/icono icono-medio'Inicio'<nav-item>")
            .And.Contain("dashboards(open)<nav-grupo-detalle|Dashboards>[")
            .And.Contain("plataforma<nav-grupo-detalle|Plataforma>[")
            .And.Contain("\"configuracion\"@configuracion/icono icono-medio'Configuración'")
            .And.NotContain("@?");

        var cliente = Describir(
            new Combinacion(Roles.Cliente, null, true, false, PerfilVocabularioTenant.Consultora, 1), iconos);
        cliente.Should().StartWith("suelto[\"\"@dashboard/icono icono-medio'Inicio'<nav-item>");
    }

    /// <summary>
    /// En el cajón móvil (<c>NavegacionMovil</c>, <c>InteractiveServer</c>) el menú vive en un
    /// circuito y la sesión puede pasar a anónima a mitad (revalidación de la cookie). La
    /// <c>AuthorizeView</c> del marcado anterior reaccionaba al nuevo estado en cascada y ocultaba
    /// los grupos al momento; el catálogo tiene que hacer lo mismo en vez de quedarse con el
    /// usuario con el que se inicializó.
    /// </summary>
    /// <summary>
    /// DDL-072, decisión del propietario 2026-09-28: el rótulo en primera persona exige perfil Cliente
    /// Directo Y usuario del propio Tenant propietario. Un Coordinador CAE externo dentro de un
    /// Tenant beneficiario Cliente Directo ve «Empresas» y «Trabajadores».
    /// </summary>
    [Theory]
    [InlineData(PerfilVocabularioTenant.ClienteDirecto, false, "Mi empresa", "Mis trabajadores")]
    [InlineData(PerfilVocabularioTenant.ClienteDirecto, true, "Empresas", "Trabajadores")]
    [InlineData(PerfilVocabularioTenant.Consultora, false, "Empresas", "Trabajadores")]
    public void Los_rotulos_en_primera_persona_exigen_perfil_ClienteDirecto_y_usuario_del_Tenant_propietario(
        PerfilVocabularioTenant perfil, bool otroTenant, string empresas, string trabajadores)
    {
        var cut = Pintar(new Combinacion(Roles.Administrador, null, true, false, perfil, 1, otroTenant), orden: null);

        string Rotulo(string href) => cut.Find($"nav.nav-principal a[href='{href}']").TextContent.Trim();
        Rotulo("empresas").Should().Be(empresas);
        Rotulo("trabajadores").Should().Be(trabajadores);
    }

    [Fact]
    public void Si_la_sesion_pasa_a_anonima_en_un_circuito_el_menu_oculta_los_grupos()
    {
        using var ctx = new BunitContext();
        ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        ctx.Services.AddLocalization();
        var auth = ctx.AddAuthorization();
        auth.SetAuthorized("usuario@prueba").SetRoles(Roles.Administrador);
        ctx.Services.AddSingleton<IOptions<ComunicacionesOptions>>(
            Options.Create(new ComunicacionesOptions { Activo = true }));
        ctx.Services.AddScoped<ContextoMarcoDelAmbito>();
        ctx.Services.AddSingleton<IMediator>(new MediatorDeMenu(
            new Combinacion(Roles.Administrador, null, true, true, PerfilVocabularioTenant.Consultora, 1)));

        var cut = ctx.Render<NavMenu>();
        cut.FindAll("details[data-grupo]").Should().NotBeEmpty("con la sesión abierta el Administrador ve sus grupos");

        auth.SetNotAuthorized();

        cut.WaitForAssertion(() => cut.FindAll("nav.nav-principal a").Select(a => a.GetAttribute("href")).Should().BeEmpty(
            "sin sesión no queda ningún enlace, igual que con la AuthorizeView anterior"));
    }

    /// <summary>
    /// Orden global guardado (decisión del 2026-09-23): recoloca grupos y enlaces, deja al final
    /// lo que no nombra, ignora identificadores que ya no existen y nunca muestra lo que el rol
    /// no permitía ver.
    /// </summary>
    [Fact]
    public void El_orden_guardado_recoloca_grupos_y_enlaces_sin_ampliar_lo_visible()
    {
        var orden = new OrdenMenuLateralDto(
            ["plataforma", "grupo-retirado", "control"],
            ["conectores-cae", "enlace-retirado", "estado-comercial"],
            Guid.NewGuid(), Guid.NewGuid(), DateTime.UtcNow);

        var administrador = Pintar(
            new Combinacion(Roles.Administrador, null, true, true, PerfilVocabularioTenant.Consultora, 1), orden);
        administrador.FindAll("details[data-grupo]").Select(d => d.GetAttribute("data-grupo")).Should().Equal(
            ["plataforma", "control", "dashboards", "negocio", "operacion", "administracion"],
            "los guardados primero y en su orden; los que el orden no nombra, al final en el orden del catálogo; " +
            "'grupo-retirado' no existe y se ignora");
        administrador.FindAll("details[data-grupo='plataforma'] a").Select(a => a.GetAttribute("href")).Should().Equal(
            ["plataforma/conectores-cae", "configuracion/comercial", "configuracion/plataforma", "delegaciones",
                "plataforma/contactos-seguridad"],
            "dentro del grupo manda la posición relativa de la lista plana de enlaces");

        var gestor = Pintar(
            new Combinacion(Roles.GestorCae, null, true, false, PerfilVocabularioTenant.Consultora, 1), orden);
        gestor.FindAll("details[data-grupo]").Select(d => d.GetAttribute("data-grupo")).Should()
            .NotContain(["plataforma", "administracion"], "el orden no es autoridad: no enseña grupos que el rol no ve")
            .And.StartWith("control");
    }

    /// <summary>
    /// La fila solo se valida al escribir: un nulo o un repetido metidos por SQL no pueden tumbar
    /// el menú de todos los Tenants.
    /// </summary>
    [Fact]
    public void La_reconciliacion_tolera_nulos_y_repetidos_de_una_fila_tocada_a_mano()
    {
        string[] catalogo = ["a", "b", "c"];

        CatalogoMenuLateral.Reconciliar(catalogo, x => x, ["c", null!, "c", "fantasma", "a"])
            .Should().Equal("c", "a", "b");
    }

    /// <summary>
    /// Mejora de la barra lateral (2026-10-04): la navegación se anuncia con nombre, cada cabecera
    /// declara si está expandida, y un grupo con un solo enlace visible va plano, sin cabecera.
    /// </summary>
    [Fact]
    public void La_barra_se_anuncia_y_los_grupos_con_cabecera_declaran_su_estado()
    {
        var cut = Pintar(new Combinacion(Roles.Administrador, null, true, true, PerfilVocabularioTenant.Consultora, 1), null);

        cut.Find("nav.nav-principal").GetAttribute("aria-label").Should().NotBeNullOrWhiteSpace();
        var cabeceras = cut.FindAll("details[data-grupo] > summary");
        cabeceras.Should().NotBeEmpty();
        foreach (var summary in cabeceras)
        {
            var detalle = summary.ParentElement!;
            summary.GetAttribute("aria-expanded").Should().Be(detalle.HasAttribute("open") ? "true" : "false");
            detalle.GetAttribute("data-abierto-defecto").Should().Be(detalle.HasAttribute("open") ? "true" : "false");
        }
    }

    [Fact]
    public void Un_grupo_con_un_solo_enlace_visible_se_pinta_plano_sin_cabecera()
    {
        // Dirección CAE ve en Administración solo «Usuarios» (Configuración y 2FA son del Administrador).
        var direccion = Pintar(new Combinacion(Roles.DireccionCae, null, true, false, PerfilVocabularioTenant.Consultora, 1), null);
        var plano = direccion.Find("[data-grupo='administracion']");

        plano.LocalName.Should().Be("div");
        plano.ClassList.Should().Contain("nav-grupo-plano");
        plano.QuerySelector("summary").Should().BeNull();
        plano.QuerySelectorAll("a").Select(a => a.GetAttribute("href")).Should().Equal("usuarios");

        // Con tres enlaces (Administrador) sí lleva cabecera.
        var administrador = Pintar(new Combinacion(Roles.Administrador, null, true, false, PerfilVocabularioTenant.Consultora, 1), null);
        administrador.Find("[data-grupo='administracion']").LocalName.Should().Be("details");
    }

    /// <summary>
    /// Barra lateral, revisión visual de la PR 1413 (marco de Design, <c>.tvm-buscam</c>): el campo «Buscar en el
    /// menú» está SIEMPRE a la vista (ya no hay una lupa que lo despliegue), con su icono decorativo dentro del
    /// recuadro y el botón de compactar al lado. Sin <c>kbd</c>, y sin <c>inert</c>: se enfoca con el teclado.
    /// </summary>
    [Fact]
    public void El_campo_Buscar_en_el_menu_esta_siempre_visible_sin_insignia_de_atajo()
    {
        var cut = Pintar(new Combinacion(Roles.Administrador, null, true, false, PerfilVocabularioTenant.Consultora, 1), null);

        var campo = cut.Find("input[data-menu-filtro]");
        campo.HasAttribute("inert").Should().BeFalse("siempre visible, el campo recibe foco por teclado");
        campo.GetAttribute("aria-label").Should().NotBeNullOrWhiteSpace();
        campo.GetAttribute("placeholder").Should().NotBeNullOrWhiteSpace();
        var recuadro = campo.Closest("[data-menu-busqueda]")!;
        recuadro.QuerySelector("[data-menu-lupa]").Should().NotBeNull("el icono va dentro del recuadro del campo");
        cut.FindAll("button[data-menu-lupa]").Should().BeEmpty("ya no hay botón de lupa que despliegue el campo");
        recuadro.HasAttribute("data-abierta").Should().BeFalse("no hay estado abierto/recogido");
        cut.Find("button[data-menu-compactar]").Should().NotBeNull("el botón de compactar acompaña al campo");
        cut.FindAll("kbd, .nav-filtro-tecla").Should().BeEmpty("el atajo «/» y su insignia se retiraron");
    }

    /// <summary>
    /// La lupa encuentra opciones de dentro de las páginas, pero solo las que el rol ya ve: la lista sale
    /// del catálogo filtrada con la visibilidad de su enlace padre y su propia condición.
    /// </summary>
    [Theory]
    [InlineData(Roles.Administrador, true, true)]
    [InlineData(Roles.DireccionCae, false, true)]
    [InlineData(Roles.GestorCae, false, true)]
    [InlineData(Roles.Consulta, false, false)]
    public void La_lupa_solo_ofrece_subopciones_que_el_rol_ya_puede_ver(string rol, bool configuracion, bool gestionDocumental)
    {
        var cut = Pintar(new Combinacion(rol, null, true, false, PerfilVocabularioTenant.Consultora, 1), null);
        var ids = cut.FindAll("[data-subopcion]").Select(a => a.GetAttribute("data-subopcion")!).ToList();

        ids.Any(i => i.StartsWith("config-")).Should().Be(configuracion, "Configuración solo existe para el Administrador");
        ids.Should().NotContain(["documentos-plantillas", "documentos-incidencias"],
            "ya son entradas del menú (plantillas, incidencias): la lupa las encuentra por su enlace");
        ids.Contains("documentos-plataformas").Should().Be(gestionDocumental);
        ids.Should().Contain("documentos-preventivo", "esa pestaña no tiene restricción propia: la ve todo el que ve Documentos");

        // Cada subopción cuelga de un enlace del menú que ESTE rol ve en su barra.
        var enlacesVisibles = cut.FindAll(".nav-fila").Select(f => f.GetAttribute("data-enlace")).ToHashSet();
        foreach (var id in ids)
            enlacesVisibles.Should().Contain(CatalogoMenuLateral.Subopciones.Single(s => s.Id == id).EnlaceId);
    }

    /// <summary>Macros.razor.cs expulsa a /not-found sin Comunicaciones:Activo: la lupa no puede ofrecerla.</summary>
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public void La_subopcion_Macros_sigue_a_Comunicaciones_activo(bool comunicaciones, bool esperada)
    {
        var cut = Pintar(new Combinacion(Roles.Administrador, null, comunicaciones, false, PerfilVocabularioTenant.Consultora, 1), null);

        cut.FindAll("[data-subopcion='config-macros']").Any().Should().Be(esperada);
        cut.FindAll("[data-subopcion='config-api']").Should().HaveCount(1, "control positivo: el resto de Configuración sigue");
    }

    [Fact]
    public void Una_subopcion_navega_a_su_ruta_directa_con_el_rotulo_y_el_padre()
    {
        var cut = Pintar(new Combinacion(Roles.Administrador, null, true, false, PerfilVocabularioTenant.Consultora, 1), null);

        var revisionIa = cut.Find("a[data-subopcion='documentos-revision-ia']");
        revisionIa.GetAttribute("href").Should().Be("documentos?pestana=revision-ia");
        revisionIa.QuerySelector(".nav-resultado-texto")!.TextContent.Trim().Should().Be("Revisión IA");
        revisionIa.QuerySelector(".nav-resultado-padre")!.TextContent.Trim().Should().Be("Documentos");

        var api = cut.Find("a[data-subopcion='config-api']");
        api.GetAttribute("href").Should().Be("configuracion/api");
        api.QuerySelector(".nav-resultado-padre")!.TextContent.Trim().Should().Be("Configuración");
        api.QuerySelector(".nav-resultado-texto")!.TextContent.Trim().Should().NotBeEmpty();
        api.HasAttribute("hidden").Should().BeTrue("nacen ocultas: el JS muestra solo las que casan con lo escrito");
    }

    [Fact]
    public void Las_subopciones_del_catalogo_tienen_padre_ids_unicos_y_rutas_relativas()
    {
        var subs = CatalogoMenuLateral.Subopciones;

        subs.Select(s => s.Id).Should().OnlyHaveUniqueItems();
        subs.Select(s => s.EnlaceId).Distinct().Should().OnlyContain(id => CatalogoMenuLateral.Enlaces.Any(e => e.Id == id));
        subs.Should().OnlyContain(s => !s.Ruta.StartsWith('/') && (s.Ruta.StartsWith(
            CatalogoMenuLateral.Enlaces.Single(e => e.Id == s.EnlaceId).Ruta)
            // Pestaña de sección sin entrada propia (Incidencias, Roles): su ruta es la de la pestaña, no la del padre.
            || CatalogoSeccionesMenu.Secciones.Any(sec => sec.EnlaceId == s.EnlaceId && sec.Pestanas.Any(p => p.Ruta == s.Ruta))),
            "la subopción vive bajo la ruta de su enlace padre (o es una pestaña de su sección): es otra vista de la misma página");
        subs.Should().OnlyContain(s => s.ClaveRotulo.Length > 0);
    }

    /// <summary>
    /// Las pestañas de gestión documental se pintan a todos pero su contenido es solo de estos roles; el
    /// catálogo duplica la lista (la constante de la página es privada), así que se vigila que coincidan.
    /// </summary>
    [Fact]
    public void Los_roles_de_gestion_documental_del_catalogo_son_los_de_la_pagina_de_Documentos()
    {
        const BindingFlags privado = BindingFlags.NonPublic | BindingFlags.Static;
        var deLaPagina = typeof(CaeManager.Web.Features.Documentos.Pages.Documentos)
            .GetField("RolesDeGestionDocumental", privado)!.GetRawConstantValue();
        var delCatalogo = typeof(CatalogoMenuLateral).GetField("RolesDeGestionDocumental", privado)!.GetRawConstantValue();

        delCatalogo.Should().NotBeNull().And.Be(deLaPagina);
    }

    [Fact]
    public void La_ruta_activa_se_anuncia_con_aria_current_y_ninguna_otra()
    {
        using var ctx = new BunitContext();
        ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        ctx.Services.AddLocalization();
        ctx.AddAuthorization().SetAuthorized("usuario@prueba").SetRoles(Roles.Administrador);
        ctx.Services.AddSingleton<IOptions<ComunicacionesOptions>>(
            Options.Create(new ComunicacionesOptions { Activo = true }));
        ctx.Services.AddScoped<ContextoMarcoDelAmbito>();
        ctx.Services.AddSingleton<IMediator>(new MediatorDeMenu(
            new Combinacion(Roles.Administrador, null, true, false, PerfilVocabularioTenant.Consultora, 1)));
        ctx.Services.GetRequiredService<NavigationManager>().NavigateTo("empresas");

        var cut = ctx.Render<NavMenu>();

        cut.FindAll("a[aria-current='page']").Select(a => a.GetAttribute("href")).Should().Equal("empresas");
        cut.FindAll("a.active").Should().HaveCount(1);
    }

    /// <summary>
    /// Defecto C1 del piloto Outbound (2026-10-08): el menú ofrecía «Mi trabajo» al rol Consulta y sus dos
    /// páginas (<c>/bandeja</c> con un Tenant autorizado, <c>/mi-trabajo</c> con varios) se lo negaban. El
    /// menú no ofrece un destino que la página niega: se compara con el <c>[Authorize]</c> de la página a
    /// la que lleva el enlace en cada caso, no con una lista escrita aquí.
    /// </summary>
    [Theory]
    [InlineData(Roles.Administrador)]
    [InlineData(Roles.DireccionCae)]
    [InlineData(Roles.CoordinadorCae)]
    [InlineData(Roles.GestorCae)]
    [InlineData(Roles.Consulta)]
    public void El_menu_ofrece_Mi_trabajo_solo_a_quien_su_pagina_autoriza(string rol)
    {
        foreach (var tenants in new[] { 1, 2 })
        {
            var pagina = tenants > 1
                ? typeof(CaeManager.Web.Features.Bandeja.Pages.MiTrabajo)
                : typeof(CaeManager.Web.Features.Bandeja.Pages.Bandeja);
            var autorizados = pagina.GetCustomAttribute<Microsoft.AspNetCore.Authorization.AuthorizeAttribute>()!.Roles!
                .Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
            autorizados.Should().NotBeEmpty("control: la página restringe por rol; si dejara de hacerlo, este test no mediría nada");

            var cut = Pintar(new Combinacion(rol, null, false, false, PerfilVocabularioTenant.Consultora, tenants), null);
            var ofrecido = cut.FindAll(".nav-fila").Any(f => f.GetAttribute("data-enlace") == "mi-trabajo");

            ofrecido.Should().Be(autorizados.Contains(rol), $"rol {rol} con {tenants} Tenant(s) autorizado(s): la página es {pagina.Name}");
        }
    }

    // Cableado del gate de la sección «Inbound» en el menú pintado (no solo en el catálogo): lo que diga
    // ILineaInboundVigente llega a ContextoMenuLateral; sin servicio o si falla, no hay sección.
    [Theory]
    [InlineData("vigente", true)]
    [InlineData("no-vigente", false)]
    [InlineData("falla", false)]
    [InlineData("sin-servicio", false)]
    public void La_seccion_Inbound_del_menu_pintado_sigue_a_la_linea_Inbound_vigente(string linea, bool esperada)
    {
        var ctx = new BunitContext();
        ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        ctx.Services.AddLocalization();
        ctx.AddAuthorization().SetAuthorized("usuario@prueba").SetRoles(Roles.Administrador);
        ctx.Services.AddSingleton<IOptions<ComunicacionesOptions>>(
            Options.Create(new ComunicacionesOptions { Activo = false }));
        ctx.Services.AddScoped<ContextoMarcoDelAmbito>();
        ctx.Services.AddSingleton<IMediator>(new MediatorDeMenu(
            new Combinacion(Roles.Administrador, null, false, false, PerfilVocabularioTenant.Consultora, 1)));
        if (linea != "sin-servicio")
            ctx.Services.AddSingleton<ILineaInboundVigente>(new LineaInboundDePrueba(linea));

        var cut = ctx.Render<NavMenu>();

        cut.FindAll("[data-grupo]").Any(g => g.GetAttribute("data-grupo") == "inbound")
            .Should().Be(esperada, $"línea Inbound «{linea}»");
    }

    // Rótulos separadores de línea (D-2, enmienda D2 del 2026-11-19): «Acredita» y «Valida» solo cuando el menú enseña las dos líneas.
    private static IRenderedComponent<NavMenu> PintarConLineaInbound(
        bool inboundVigente, string rol = Roles.Administrador, PendientesDePrueba? pendientes = null)
    {
        var ctx = new BunitContext();
        ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        ctx.Services.AddLocalization();
        ctx.AddAuthorization().SetAuthorized("usuario@prueba").SetRoles(rol);
        ctx.Services.AddSingleton<IOptions<ComunicacionesOptions>>(Options.Create(new ComunicacionesOptions { Activo = false }));
        ctx.Services.AddScoped<ContextoMarcoDelAmbito>();
        if (pendientes is not null)
        {
            ctx.Services.AddSingleton<ITenantActual>(new TenantEfectivoDePrueba(Guid.NewGuid()));
            ctx.Services.AddSingleton(pendientes.Puerta);
            ctx.Services.AddSingleton<IAutorizacionInbound>(pendientes);
            ctx.Services.AddScoped<IContadorAsignacionesPendientesMenu, ContadorAsignacionesPendientesConBackend>();
            ctx.Services.AddScoped<RefrescoContadoresMenu>();
        }
        ctx.Services.AddSingleton<IMediator>(new MediatorDeMenu(
            new Combinacion(rol, null, false, false, PerfilVocabularioTenant.Consultora, 1), pendientes: pendientes));
        ctx.Services.AddSingleton<ILineaInboundVigente>(new LineaInboundDePrueba(inboundVigente ? "vigente" : "no-vigente"));
        return ctx.Render<NavMenu>();
    }

    [Theory]
    [InlineData("es-ES", 1, "1 asignación de trabajador pendiente de decisión")]
    [InlineData("es-ES", 3, "3 asignaciones de trabajadores pendientes de decisión")]
    [InlineData("ca-ES", 1, "1 assignació d’un treballador pendent de decisió")]
    [InlineData("ca-ES", 3, "3 assignacions de treballadors pendents de decisió")]
    public void El_contador_solo_acompana_a_Configuracion_y_no_repite_al_repintar(string cultura, int total, string nombre)
    {
        var anterior = System.Globalization.CultureInfo.CurrentUICulture;
        System.Globalization.CultureInfo.CurrentUICulture = System.Globalization.CultureInfo.GetCultureInfo(cultura);
        try
        {
            var pendientes = new PendientesDePrueba { Total = total };
            var cut = PintarConLineaInbound(true, pendientes: pendientes);
            cut.Render();

            cut.FindAll(".nav-asignaciones-pendientes").Should().ContainSingle();
            var cifra = cut.Find("[data-enlace='inbound-configuracion'] a .nav-asignaciones-pendientes");
            cifra.TextContent.Should().Be(total.ToString());
            cifra.GetAttribute("aria-label").Should().Be(nombre);
            pendientes.Consultas.Should().Be(1);
        }
        finally
        {
            System.Globalization.CultureInfo.CurrentUICulture = anterior;
        }
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public void Sin_linea_o_sin_capacidad_no_hay_contador_ni_consulta(bool vigente, bool gestionar)
    {
        var pendientes = new PendientesDePrueba { Gestionar = gestionar };
        var cut = PintarConLineaInbound(vigente, pendientes: pendientes);

        cut.FindAll(".nav-asignaciones-pendientes").Should().BeEmpty();
        pendientes.Consultas.Should().Be(0);
    }

    [Fact]
    public void La_capacidad_se_comprueba_dentro_de_la_puerta_y_se_libera_antes_de_MediatR()
    {
        var pendientes = new PendientesDePrueba();
        PintarConLineaInbound(true, pendientes: pendientes);

        pendientes.CapacidadDentro.Should().BeTrue();
        pendientes.ConsultaDentro.Should().BeFalse();
    }

    [Fact]
    public async Task Perder_la_capacidad_oculta_el_total_sin_volver_a_consultar()
    {
        var pendientes = new PendientesDePrueba();
        var cut = PintarConLineaInbound(true, pendientes: pendientes);
        cut.FindAll(".nav-asignaciones-pendientes").Should().ContainSingle();
        pendientes.Gestionar = false;

        await cut.InvokeAsync(cut.Services.GetRequiredService<RefrescoContadoresMenu>().Solicitar);

        pendientes.Consultas.Should().Be(1);
        cut.FindAll(".nav-asignaciones-pendientes").Should().BeEmpty();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Un_fallo_o_un_cero_retiran_la_cifra_anterior_y_conservan_el_enlace(bool fallo)
    {
        var pendientes = new PendientesDePrueba();
        var cut = PintarConLineaInbound(true, pendientes: pendientes);
        cut.FindAll(".nav-asignaciones-pendientes").Should().ContainSingle();
        pendientes.Fallar = fallo;
        pendientes.Total = 0;

        await cut.InvokeAsync(cut.Services.GetRequiredService<RefrescoContadoresMenu>().Solicitar);

        pendientes.Consultas.Should().Be(2);
        cut.FindAll(".nav-asignaciones-pendientes").Should().BeEmpty();
        cut.FindAll("[data-enlace='inbound-configuracion'] a").Should().ContainSingle();
    }

    [Fact]
    public void Con_solo_la_linea_Outbound_el_menu_no_lleva_rotulos_de_linea()
    {
        var cut = PintarConLineaInbound(inboundVigente: false);

        cut.FindAll(".nav-linea-rotulo").Should().BeEmpty("con una sola línea visible el menú queda como siempre");
        cut.FindAll("[data-grupo]").Select(g => g.GetAttribute("data-grupo")).Should().Contain(["negocio", "operacion", "control"])
            .And.NotContain("inbound");
    }

    [Fact]
    public void Con_Outbound_e_Inbound_aparecen_los_dos_rotulos_cada_uno_antes_de_su_tramo()
    {
        var cut = PintarConLineaInbound(inboundVigente: true);

        var rotulos = cut.FindAll(".nav-linea-rotulo");
        rotulos.Select(r => r.GetAttribute("data-linea")).Should().Equal(["inbound", "outbound"], "primero Valida, y cada rótulo una sola vez");

        var inbound = cut.Find(".nav-linea-rotulo[data-linea=inbound]");
        inbound.PreviousElementSibling!.GetAttribute("data-grupo").Should().Be("inicio", "Inicio queda arriba, común a las dos líneas");
        inbound.NextElementSibling!.GetAttribute("data-grupo").Should().Be("inbound");

        var cierreDeInbound = cut.Find("[data-grupo=dashboards]").PreviousElementSibling!;
        cierreDeInbound.LocalName.Should().Be("hr", "Dashboards es común a las dos líneas: una regla sin texto cierra el tramo de Valida");
        cierreDeInbound.ClassList.Should().Contain("nav-linea-fin");
        cierreDeInbound.PreviousElementSibling!.GetAttribute("data-grupo").Should().Be("inbound-config");

        var outbound = cut.Find(".nav-linea-rotulo[data-linea=outbound]");
        outbound.PreviousElementSibling!.GetAttribute("data-grupo").Should().Be("dashboards");
        outbound.NextElementSibling!.GetAttribute("data-grupo").Should().Be("negocio");

        var cierre = cut.Find("[data-grupo=administracion]").PreviousElementSibling!;
        cierre.LocalName.Should().Be("hr", "Administración queda fuera del tramo de Outbound, cerrado por una regla sin texto");
        cierre.ClassList.Should().Contain("nav-linea-fin");
        cierre.PreviousElementSibling!.GetAttribute("data-grupo").Should().Be("control");
    }

    [Theory]
    [InlineData("es-ES", "Acredita", "Valida")]
    [InlineData("ca-ES", "Acredita", "Valida")]
    public void Los_rotulos_de_linea_llevan_el_texto_correcto_en_cada_idioma(string cultura, string outbound, string inbound)
    {
        var anterior = (System.Globalization.CultureInfo.CurrentCulture, System.Globalization.CultureInfo.CurrentUICulture);
        System.Globalization.CultureInfo.CurrentCulture = System.Globalization.CultureInfo.CurrentUICulture =
            System.Globalization.CultureInfo.GetCultureInfo(cultura);
        try
        {
            var cut = PintarConLineaInbound(inboundVigente: true);

            cut.Find(".nav-linea-rotulo[data-linea=outbound]").TextContent.Trim().Should().Be(outbound);
            cut.Find(".nav-linea-rotulo[data-linea=inbound]").TextContent.Trim().Should().Be(inbound);

            // Con valores iguales al neutral, ResourceManager caería a él si faltara la clave en ca-ES: se comprueba que está en su
            // propio recurso. es-ES es el neutral (no hay .es-ES.resx) y lo cubre la aserción de arriba.
            if (cultura == "ca-ES")
            {
                var recurso = new System.Resources.ResourceManager(typeof(CaeManager.Web.Recursos.TextosComunes))
                    .GetResourceSet(System.Globalization.CultureInfo.GetCultureInfo(cultura), createIfNotExists: true, tryParents: false);
                recurso.Should().NotBeNull($"existe el recurso {cultura}");
                recurso!.GetString("MenuLineaOutbound").Should().Be(outbound);
                recurso.GetString("MenuLineaInboundTce").Should().Be(inbound);
            }
        }
        finally
        {
            (System.Globalization.CultureInfo.CurrentCulture, System.Globalization.CultureInfo.CurrentUICulture) = anterior;
        }
    }

    // D2 (Chris, 2026-11-19): en pantalla no hay jerga interna. Mira el texto y los atributos legibles (title, aria-label), no los
    // identificadores (data-*, href, clases), que conservan «inbound» por diseño.
    private static readonly Regex JergaInternaVisible =
        new(@"Inbound|Outbound|\bTCE\b|\bTEC\b|Asignaci(?:[oó]n|ones) de (?:Operaci(?:[oó]n|ones)|Cartera)|Assignaci(?:[oó]|ons) d(?:e |['’])(?:Operaci(?:[oó]|ons)|Cartera)", RegexOptions.CultureInvariant);

    private static string TextoYAtributosVisibles(IRenderedComponent<NavMenu> cut) =>
        string.Join(" | ", cut.Nodes.Select(n => n.TextContent))
            + " | " + string.Join(" | ", cut.FindAll("[title], [aria-label]").Select(e => e.GetAttribute("title") + " " + e.GetAttribute("aria-label")));

    [Theory]
    [InlineData("es-ES", "Validación de contratistas", "Configuración", "Reglas de validación")]
    [InlineData("ca-ES", "Validació de contractistes", "Configuració", "Regles de validació")]
    public void El_menu_de_Valida_pinta_grupo_Configuracion_y_Reglas_de_validacion_sin_jerga_interna(string cultura, string grupo, string configuracion, string reglas)
    {
        var anterior = (System.Globalization.CultureInfo.CurrentCulture, System.Globalization.CultureInfo.CurrentUICulture);
        System.Globalization.CultureInfo.CurrentCulture = System.Globalization.CultureInfo.CurrentUICulture =
            System.Globalization.CultureInfo.GetCultureInfo(cultura);
        try
        {
            var cut = PintarConLineaInbound(inboundVigente: true);

            cut.Find("[data-grupo=inbound] summary .nav-grupo-rotulo").TextContent.Trim().Should().Be(grupo);
            var enlaces = cut.FindAll("a").Select(a => (Href: a.GetAttribute("href"), Texto: Regex.Replace(a.TextContent, @"\s+", " ").Trim())).ToList();
            enlaces.Should().Contain(("inbound/plantillas", configuracion));
            enlaces.Should().Contain(("inbound/gobierno", reglas));

            var visible = TextoYAtributosVisibles(cut);
            visible.Should().Contain(grupo, "control: el instrumento lee el texto del menú");
            JergaInternaVisible.Matches(visible).Select(m => m.Value).Should().BeEmpty("el menú no nombra el producto ni el modelo interno");
        }
        finally
        {
            (System.Globalization.CultureInfo.CurrentCulture, System.Globalization.CultureInfo.CurrentUICulture) = anterior;
        }
    }

    [Theory]
    [InlineData("Inbound")]
    [InlineData("Outbound")]
    [InlineData("Tenant TCE")]
    [InlineData("Tenant TEC")]
    [InlineData("Asignación de Operación")]
    [InlineData("Asignación de Cartera")]
    public void El_detector_de_jerga_del_menu_salta_con_cada_termino_prohibido(string termino)
    {
        // Control positivo del instrumento: sin él, un NotContain sobre un texto que nunca contiene nada pasaría en vacío.
        JergaInternaVisible.IsMatch($"Reglas de {termino} Mis centros").Should().BeTrue();
    }

    [Fact]
    public void El_rotulo_de_linea_es_un_encabezado_sin_enlace_ni_foco()
    {
        var cut = PintarConLineaInbound(inboundVigente: true);

        foreach (var rotulo in cut.FindAll(".nav-linea-rotulo"))
        {
            rotulo.LocalName.Should().Be("h2", "un lector de pantalla lo anuncia como encabezado de cada tramo");
            rotulo.QuerySelectorAll("a, button, input, [tabindex]").Should().BeEmpty();
            rotulo.HasAttribute("tabindex").Should().BeFalse();
            rotulo.Closest("a, summary, button").Should().BeNull("no es clicable");
        }
    }

    private static CatalogoMenuLateral.GrupoVisible Grupo(string id, LineaMenu linea, int enlaces = 1) =>
        new(new GrupoMenuLateral(id, id, true, _ => true, linea),
            Enumerable.Range(0, enlaces).Select(i => new EnlaceMenuLateral($"{id}-{i}", id, id, "x", id)).ToList());

    [Fact]
    public void RotulosDeLinea_con_una_sola_linea_con_enlaces_no_rotula_nada()
    {
        CatalogoMenuLateral.RotulosDeLinea([Grupo("dashboards", LineaMenu.SinLinea), Grupo("negocio", LineaMenu.Outbound),
            Grupo("control", LineaMenu.Outbound), Grupo("administracion", LineaMenu.SinLinea)]).Should().BeEmpty();
        CatalogoMenuLateral.RotulosDeLinea([Grupo("negocio", LineaMenu.Outbound), Grupo("inbound", LineaMenu.Inbound, enlaces: 0)])
            .Should().BeEmpty("un grupo sin enlaces no se pinta y no cuenta como línea visible");
    }

    [Fact]
    public void RotulosDeLinea_rotula_cada_cambio_de_linea_aunque_el_orden_guardado_las_intercale()
    {
        var rotulos = CatalogoMenuLateral.RotulosDeLinea([
            Grupo("negocio", LineaMenu.Outbound), Grupo("administracion", LineaMenu.SinLinea), Grupo("operacion", LineaMenu.Outbound),
            Grupo("inbound", LineaMenu.Inbound), Grupo("control", LineaMenu.Outbound)]);

        // Administración, en medio de un tramo, lo cierra (SinLinea) y Operación reabre Outbound.
        rotulos.Should().BeEquivalentTo(new Dictionary<string, LineaMenu>
        {
            ["negocio"] = LineaMenu.Outbound,
            ["administracion"] = LineaMenu.SinLinea,
            ["operacion"] = LineaMenu.Outbound,
            ["inbound"] = LineaMenu.Inbound,
            ["control"] = LineaMenu.Outbound,
        });
    }

    [Fact]
    public void RotulosDeLinea_cierra_el_tramo_con_el_primer_grupo_sin_linea_y_no_con_los_siguientes()
    {
        CatalogoMenuLateral.RotulosDeLinea([
            Grupo("inicio", LineaMenu.SinLinea), Grupo("negocio", LineaMenu.Outbound), Grupo("inbound", LineaMenu.Inbound),
            Grupo("administracion", LineaMenu.SinLinea), Grupo("plataforma", LineaMenu.SinLinea)])
            .Should().BeEquivalentTo(new Dictionary<string, LineaMenu>
            {
                ["negocio"] = LineaMenu.Outbound,
                ["inbound"] = LineaMenu.Inbound,
                ["administracion"] = LineaMenu.SinLinea,
            }, "Inicio, antes de todo tramo, no lleva nada; Plataforma sigue al cierre de Administración");
    }

    [Fact]
    public void El_catalogo_asigna_su_linea_a_cada_grupo()
    {
        CatalogoMenuLateral.Grupos.ToDictionary(g => g.Id, g => g.Linea).Should().BeEquivalentTo(new Dictionary<string, LineaMenu>
        {
            ["inicio"] = LineaMenu.SinLinea,
            ["dashboards"] = LineaMenu.SinLinea,
            ["negocio"] = LineaMenu.Outbound,
            ["operacion"] = LineaMenu.Outbound,
            ["control"] = LineaMenu.Outbound,
            ["inbound"] = LineaMenu.Inbound,
            ["inbound-config"] = LineaMenu.Inbound,
            ["inbound-control-acceso"] = LineaMenu.Inbound,
            ["inbound-tec"] = LineaMenu.SinLinea,
            ["administracion"] = LineaMenu.SinLinea,
            ["plataforma"] = LineaMenu.SinLinea,
        });
    }

    // Grupo «Mis Clientes» del Tenant TEC (demo P4, D6) en el menú pintado: lo que diga IEsTenantTecInbound llega a
    // ContextoMenuLateral; sin servicio o si falla, no hay grupo. Independiente de la línea Inbound.
    private static IRenderedComponent<NavMenu> PintarConTenantTec(string tenantTec, string rol = Roles.Administrador, bool lineaInbound = false)
    {
        var ctx = new BunitContext();
        ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        ctx.Services.AddLocalization();
        ctx.AddAuthorization().SetAuthorized("usuario@prueba").SetRoles(rol);
        ctx.Services.AddSingleton<IOptions<ComunicacionesOptions>>(Options.Create(new ComunicacionesOptions { Activo = false }));
        ctx.Services.AddScoped<ContextoMarcoDelAmbito>();
        ctx.Services.AddSingleton<IMediator>(new MediatorDeMenu(
            new Combinacion(rol, null, false, false, PerfilVocabularioTenant.Consultora, 1)));
        ctx.Services.AddSingleton<ILineaInboundVigente>(new LineaInboundDePrueba(lineaInbound ? "vigente" : "no-vigente"));
        if (tenantTec != "sin-servicio")
            ctx.Services.AddSingleton<IEsTenantTecInbound>(new TenantTecDePrueba(tenantTec));
        return ctx.Render<NavMenu>();
    }

    [Theory]
    [InlineData("concedida", true)]
    [InlineData("sin-autorizacion", false)]
    [InlineData("falla", false)]
    [InlineData("sin-servicio", false)]
    public void El_grupo_del_Tenant_TEC_del_menu_pintado_sigue_a_la_autorizacion_concedida(string tenantTec, bool esperado)
    {
        var cut = PintarConTenantTec(tenantTec);

        cut.FindAll("[data-grupo]").Any(g => g.GetAttribute("data-grupo") == "inbound-tec").Should().Be(esperado, $"Tenant TEC «{tenantTec}»");
        cut.FindAll("[data-grupo]").Any(g => g.GetAttribute("data-grupo") == "inbound")
            .Should().BeFalse("sin la línea Inbound no hay sección del Tenant TCE, con o sin grupo del Tenant TEC");
        cut.FindAll(".nav-linea-rotulo").Should().BeEmpty("con una sola línea de producto visible no hay rótulos; el grupo del Tenant TEC no es una línea");
    }

    [Fact]
    public void Quien_no_es_Administrador_no_ve_el_grupo_del_Tenant_TEC_pintado()
    {
        var cut = PintarConTenantTec("concedida", Roles.GestorCae);

        cut.FindAll("[data-grupo]").Select(g => g.GetAttribute("data-grupo")).Should().NotContain("inbound-tec");
        cut.FindAll("[data-enlace]").Select(e => e.GetAttribute("data-enlace")).Should().NotContain("inbound-requerimientos").And.NotContain("inbound-mis-contratos-acceso");
    }

    [Theory]
    [InlineData("es-ES", "Mis Clientes", "Requerimientos", "Mis contratos de acceso", "Quién lee mis documentos", "Carnés de mis trabajadores", "Mis ingresos")]
    [InlineData("ca-ES", "Els meus Clients", "Requeriments", "Els meus contractes d'accés", "Qui llegeix els meus documents", "Carnets dels meus treballadors", "Els meus ingressos")]
    public void El_grupo_del_Tenant_TEC_pinta_titulo_y_enlaces_en_cada_idioma(
        string cultura, string titulo, string requerimientos, string contratosAcceso, string quienLee, string credenciales, string misIngresos)
    {
        var anterior = (System.Globalization.CultureInfo.CurrentCulture, System.Globalization.CultureInfo.CurrentUICulture);
        System.Globalization.CultureInfo.CurrentCulture = System.Globalization.CultureInfo.CurrentUICulture =
            System.Globalization.CultureInfo.GetCultureInfo(cultura);
        try
        {
            var cut = PintarConTenantTec("concedida");

            var grupo = cut.Find("[data-grupo=inbound-tec]");
            grupo.QuerySelector("summary .nav-grupo-rotulo")!.TextContent.Trim().Should().Be(titulo);
            grupo.QuerySelectorAll("a").Select(a => (Href: a.GetAttribute("href"), Texto: Regex.Replace(a.TextContent, @"\s+", " ").Trim()))
                .Should().Equal(("inbound/requerimientos", requerimientos), ("inbound/mis-contratos-acceso", contratosAcceso), ("inbound/quien-lee", quienLee),
                    ("inbound/credenciales", credenciales), ("inbound/mis-ingresos", misIngresos));
            grupo.HasAttribute("open").Should().BeTrue("nace abierto");
            JergaInternaVisible.Matches(TextoYAtributosVisibles(cut)).Select(m => m.Value).Should().BeEmpty("el menú no nombra el producto ni el modelo interno");
        }
        finally
        {
            (System.Globalization.CultureInfo.CurrentCulture, System.Globalization.CultureInfo.CurrentUICulture) = anterior;
        }
    }

    [Fact]
    public void El_grupo_del_Tenant_TEC_tiene_su_texto_en_el_recurso_catalan_propio()
    {
        // Con valores que coinciden con el neutral, ResourceManager caería a él si faltara la clave en ca-ES: se comprueba que está
        // en su propio recurso y que el catalán no repite el castellano.
        var recurso = new System.Resources.ResourceManager(typeof(CaeManager.Web.Recursos.TextosComunes))
            .GetResourceSet(System.Globalization.CultureInfo.GetCultureInfo("ca-ES"), createIfNotExists: true, tryParents: false);
        recurso.Should().NotBeNull();

        recurso!.GetString("MenuGrupoInboundTec").Should().Be("Els meus Clients");
        recurso.GetString("MenuInboundRequerimientos").Should().Be("Requeriments");
        recurso.GetString("MenuInboundMisContratosAcceso").Should().Be("Els meus contractes d'accés");
        recurso.GetString("MenuInboundQuienLee").Should().Be("Qui llegeix els meus documents");
        recurso.GetString("MenuInboundMisIngresos").Should().Be("Els meus ingressos");
    }

    private sealed class TenantTecDePrueba(string estado) : IEsTenantTecInbound
    {
        public Task<bool> EsAsync(CancellationToken cancellationToken = default) => estado switch
        {
            "concedida" => Task.FromResult(true),
            "falla" => throw new InvalidOperationException("lectura de autorizaciones no disponible"),
            _ => Task.FromResult(false),
        };
    }

    private sealed class LineaInboundDePrueba(string linea) : ILineaInboundVigente
    {
        public Task<bool> EstaVigenteAsync(CancellationToken cancellationToken = default) => linea switch
        {
            "vigente" => Task.FromResult(true),
            "falla" => throw new InvalidOperationException("lectura de la línea no disponible"),
            _ => Task.FromResult(false),
        };
    }

    private static IRenderedComponent<NavMenu> Pintar(Combinacion c, OrdenMenuLateralDto? orden)
    {
        var ctx = new BunitContext();
        ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        ctx.Services.AddLocalization();
        ctx.AddAuthorization().SetAuthorized("usuario@prueba").SetRoles(c.Rol);
        ctx.Services.AddSingleton<IOptions<ComunicacionesOptions>>(
            Options.Create(new ComunicacionesOptions { Activo = c.Comunicaciones }));
        ctx.Services.AddScoped<ContextoMarcoDelAmbito>();
        ctx.Services.AddSingleton<IMediator>(new MediatorDeMenu(c, orden));
        return ctx.Render<NavMenu>();
    }

    private static Dictionary<string, string> CatalogoDeIconos()
    {
        using var ctx = new BunitContext();
        return NombresIcono.ToDictionary(
            nombre => HuellaSvg(ctx.Render<Icono>(p => p.Add(i => i.Nombre, nombre)).Find("svg")),
            nombre => nombre);
    }

    private static string HuellaSvg(IElement svg) => Regex.Replace(svg.InnerHtml, @"\s+", "");

    private static string Describir(Combinacion c, Dictionary<string, string> iconos)
    {
        using var ctx = new BunitContext();
        ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        ctx.Services.AddLocalization();
        var auth = ctx.AddAuthorization();
        if (c.Rol != "(sin rol)")
            auth.SetAuthorized("usuario@prueba").SetRoles(c.Rol);
        else
            auth.SetAuthorized("usuario@prueba");

        ctx.Services.AddSingleton<IOptions<ComunicacionesOptions>>(
            Options.Create(new ComunicacionesOptions { Activo = c.Comunicaciones }));
        ctx.Services.AddScoped<ContextoMarcoDelAmbito>();
        ctx.Services.AddSingleton<IMediator>(new MediatorDeMenu(c));
        if (c.Vista is { } vista)
            ctx.Services.AddSingleton<IVistaDemoActual>(new VistaDemoFija(vista));

        ctx.Services.GetRequiredService<NavigationManager>().NavigateTo("empresas");
        var cut = ctx.Render<NavMenu>();

        var sb = new StringBuilder();
        var nav = cut.Find("nav.nav-principal");
        var enSuelto = false;
        foreach (var el in nav.Descendants<IElement>())
        {
            var esGrupo = el.LocalName == "details"
                          || (el.LocalName == "div" && el.ClassList.Contains("nav-grupo-detalle"));
            if (esGrupo)
            {
                if (enSuelto) { sb.Append("] "); enSuelto = false; }
                // Un grupo con un solo enlace se pinta plano: sin cabecera y sin «open».
                var titulo = el.QuerySelector("summary > span")?.TextContent.Trim();
                sb.Append($"{el.GetAttribute("data-grupo")}{(el.HasAttribute("open") ? "(open)" : "")}" +
                          $"<{el.GetAttribute("class")}|{titulo}>[");
                foreach (var a in el.QuerySelectorAll("a"))
                    sb.Append(Enlace(a, iconos)).Append("; ");
                sb.Append("] ");
            }
            else if (el.LocalName == "a" && el.Closest(".nav-grupo-detalle") is null && el.Closest("[data-menu-fijados]") is null
                     // Los resultados de la lupa no son enlaces del menú: los cubren los tests de búsqueda.
                     && el.Closest("[data-menu-resultados]") is null)
            {
                if (!enSuelto) { sb.Append("suelto["); enSuelto = true; }
                sb.Append(Enlace(el, iconos)).Append("; ");
            }
        }
        if (enSuelto) sb.Append("] ");
        return sb.ToString().TrimEnd();
    }

    private static string Enlace(IElement a, Dictionary<string, string> iconos)
    {
        var svg = a.QuerySelector("svg");
        var icono = svg is null ? "-" : iconos.GetValueOrDefault(HuellaSvg(svg), "?") + "/" + svg.GetAttribute("class");
        var texto = Regex.Replace(a.TextContent, @"\s+", " ").Trim();
        var clase = a.GetAttribute("class");
        return $"\"{a.GetAttribute("href")}\"@{icono}'{texto}'<{clase}>";
    }

    private sealed class PendientesDePrueba : IAutorizacionInbound
    {
        public bool Gestionar { get; set; } = true;
        public int Total { get; set; } = 1;
        public bool Fallar { get; set; }
        public int Consultas { get; private set; }

        public PuertaAccesoDatos Puerta { get; } = new();
        public bool? CapacidadDentro { get; private set; }
        public bool? ConsultaDentro { get; private set; }

        // La retención solo se concede al flujo que tiene la puerta.
        private bool DentroDeLaPuerta() =>
            Puerta.RetenerHastaSalir(new object(), () => { }, () => ValueTask.CompletedTask);

        public Task<bool> TieneAsync(CapacidadInbound capacidad, CancellationToken cancellationToken)
        {
            CapacidadDentro = DentroDeLaPuerta();
            return Task.FromResult(capacidad == CapacidadInbound.GestionarInbound && Gestionar);
        }

        public int Leer()
        {
            ConsultaDentro = DentroDeLaPuerta();
            Consultas++;
            return Fallar ? throw new InvalidOperationException() : Total;
        }
    }

    private sealed class MediatorDeMenu(Combinacion c, OrdenMenuLateralDto? orden = null, PendientesDePrueba? pendientes = null) : IMediator
    {
        public Task<TResponse> Send<TResponse>(IRequest<TResponse> request, CancellationToken cancellationToken = default) =>
            Task.FromResult((TResponse)(request switch
            {
                ContarAsignacionesPendientesQuery => pendientes!.Leer(),
                ObtenerPerfilVocabularioActualQuery => (object)c.Perfil,
                UsaRotulosPrimeraPersonaQuery => c.Perfil == PerfilVocabularioTenant.ClienteDirecto && !c.OtroTenant,
                EsAdministradorPlataformaQuery => c.AdminPlataforma,
                // Sin Workspace operativo derivado, el rol de origen es el del claim.
                ParticipaEnIncorporacionCarteraQuery => c.Rol is Roles.CoordinadorCae or Roles.GestorCae,
                ObtenerClientesAutorizadosQuery => Enumerable.Range(0, c.Tenants)
                    .Select(i => new ClienteAutorizadoDto(Guid.NewGuid(), $"Tenant {i}", i == 0))
                    .ToList() as IReadOnlyList<ClienteAutorizadoDto>,
                ObtenerOrdenMenuLateralQuery => orden,
                // El contexto del marco se compone con el handler real sobre las respuestas de arriba (todas síncronas).
                CaeManager.Application.Marco.Queries.ObtenerContextoMarco.ObtenerContextoMarcoQuery =>
                    ContextoMarcoDePrueba.ComponerAsync(this, cancellationToken).GetAwaiter().GetResult(),
                _ => throw new NotSupportedException($"Consulta no prevista en este test: {request.GetType().Name}.")
            })!);

        public Task Send<TRequest>(TRequest request, CancellationToken cancellationToken = default) where TRequest : IRequest =>
            throw new NotSupportedException();
        public Task<object?> Send(object request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public IAsyncEnumerable<TResponse> CreateStream<TResponse>(IStreamRequest<TResponse> request, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public IAsyncEnumerable<object?> CreateStream(object request, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public Task Publish(object notification, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task Publish<TNotification>(TNotification notification, CancellationToken cancellationToken = default)
            where TNotification : INotification => throw new NotSupportedException();
    }

    private sealed class VistaDemoFija(VistaDemo vista) : IVistaDemoActual
    {
        public Task<bool> EstaDisponibleAsync(CancellationToken cancellationToken = default) => Task.FromResult(true);
        public Task<VistaDemoEfectiva?> ObtenerEfectivaAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<VistaDemoEfectiva?>(new VistaDemoEfectiva(vista, null));
        public Task<IReadOnlyList<GestorDeVistaDemo>> ObtenerGestoresElegiblesAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<GestorDeVistaDemo>>([]);
        public Task<IReadOnlyList<Guid>?> ObtenerTenantIdsAcotadosAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<Guid>?>(null);
    }
}
