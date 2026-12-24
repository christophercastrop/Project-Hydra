using System.Security.Claims;
using CaeManager.Domain.Tenants;
using CaeManager.Infrastructure.Identity;
using CaeManager.Web.Components.Layout;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;

namespace CaeManager.Web.Tests;

/// <summary>
/// Reparto y orden por defecto de Negocio, Operación y Control (reparto del propietario del 2026-09-29;
/// el orden de Negocio y de Control es, desde el 2026-10-18, el del marco de Design, DDL-083), sobre <see cref="CatalogoMenuLateral.Visibles"/> directamente, sin pintar el menú:
/// el orden de los tres grupos, que el reagrupado no cambió qué enlaces ve cada rol y que un orden
/// global guardado ANTES del cambio no puede devolver un enlace a su grupo anterior.
/// </summary>
public class CatalogoMenuLateralRepartoTests
{
    private static ContextoMenuLateral Contexto(
        string rol, bool comunicaciones = true, bool adminPlataforma = false, bool variosTenants = false,
        bool lineaInbound = false) =>
        new(new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Role, rol)], "prueba")),
            null, comunicaciones, adminPlataforma, PerfilVocabularioTenant.Consultora, variosTenants,
            ParticipaEnIncorporacionCartera: rol is Roles.CoordinadorCae or Roles.GestorCae, LineaInboundVigente: lineaInbound);

    private static List<string> Ids(IReadOnlyList<CatalogoMenuLateral.GrupoVisible> visibles, string grupo) =>
        visibles.Single(g => g.Grupo.Id == grupo).Enlaces.Select(e => e.Id).ToList();

    [Fact]
    public void El_orden_por_defecto_de_Negocio_Operacion_y_Control_es_el_del_marco_de_Design()
    {
        var visibles = CatalogoMenuLateral.Visibles(Contexto(Roles.Administrador));

        visibles.Select(g => g.Grupo.Id).Should().Equal(
            ["inicio", "dashboards", "negocio", "operacion", "control", "administracion", "plataforma"]);
        Ids(visibles, "negocio").Should().Equal(
            ["empresas", "subcontratas", "trabajadores", "clientes", "centros", "documentos", "plantillas", "vehiculos", "proyectos"]);
        Ids(visibles, "operacion").Should().Equal(
            ["mi-trabajo", "comunicaciones", "gestiones", "visitas", "herramientas-pdf", "incidencias"]);
        Ids(visibles, "control").Should().Equal(
            ["alertas", "calendario", "reportes", "facturacion", "conectar-extension"]);
    }

    [Fact]
    public void Con_Comunicaciones_apagado_Operacion_pierde_solo_ese_enlace_y_conserva_el_orden()
    {
        var visibles = CatalogoMenuLateral.Visibles(Contexto(Roles.Administrador, comunicaciones: false));

        Ids(visibles, "operacion").Should().Equal(["mi-trabajo", "gestiones", "visitas", "herramientas-pdf", "incidencias"]);
    }

    [Fact]
    public void Mi_trabajo_conserva_su_ruta_contextual_al_pasar_a_Operacion_y_tiene_icono_propio()
    {
        var miTrabajo = CatalogoMenuLateral.Enlaces.Single(e => e.Id == "mi-trabajo");

        miTrabajo.GrupoId.Should().Be("operacion");
        miTrabajo.Icono.Should().Be("mi-trabajo", "ya no comparte la campana con Alertas");
        miTrabajo.RutaPara(Contexto(Roles.GestorCae, variosTenants: false)).Should().Be("bandeja");
        miTrabajo.RutaPara(Contexto(Roles.GestorCae, variosTenants: true)).Should().Be("mi-trabajo");
    }

    [Fact]
    public void Cada_enlace_movido_esta_en_su_grupo_nuevo_y_ningun_otro_cambio_de_grupo()
    {
        var grupoPorId = CatalogoMenuLateral.Enlaces.ToDictionary(e => e.Id, e => e.GrupoId);

        grupoPorId["vehiculos"].Should().Be("negocio");
        grupoPorId["proyectos"].Should().Be("negocio");
        grupoPorId["mi-trabajo"].Should().Be("operacion");
        grupoPorId["conectar-extension"].Should().Be("control");
        // El resto de grupos y de enlaces, tal como estaban.
        grupoPorId.Where(p => p.Value is "inicio" or "dashboards" or "administracion" or "plataforma")
            .Select(p => p.Key).Should().BeEquivalentTo(
            [
                "dashboard", "vision-cartera", "dashboard-ejecutivo", "indicadores-ia-bpo",
                "usuarios", "configuracion", "auditoria",
                "plataforma-administracion", "delegaciones", "estado-comercial", "conectores-cae",
                // Enlace nuevo de Plataforma (aviso de violaciones de seguridad, incremento 3a), no un cambio de grupo.
                "contactos-seguridad",
            ]);
    }

    /// <summary>
    /// El reagrupado no da ni quita visibilidad: el conjunto de enlaces que ve cada rol es el de
    /// antes (lista literal, escrita a partir de las Condicion y las Visible previas al cambio),
    /// con independencia de en qué grupo esté cada miTrabajo. Decisión posterior (defecto C1 del
    /// piloto Outbound, 2026-10-08): el rol Consulta deja de ver «Mi trabajo», porque las dos
    /// páginas a las que lleva le deniegan el acceso. Design (2026-10-17) sacó «Incidencias» del menú (pestaña de la
    /// sección Documentos) y la PR8 del lienzo sin pestañas la devolvió a Operación, además de dar entrada propia a «Plantillas».
    /// </summary>
    [Theory]
    [InlineData(Roles.Administrador, true)]
    [InlineData(Roles.DireccionCae, false)]
    [InlineData(Roles.CoordinadorCae, false)]
    [InlineData(Roles.GestorCae, false)]
    [InlineData(Roles.Consulta, false)]
    public void El_reagrupado_no_cambia_que_enlaces_ve_cada_rol(string rol, bool adminPlataforma)
    {
        var visibles = CatalogoMenuLateral.Visibles(Contexto(rol, adminPlataforma: adminPlataforma));
        var vistos = visibles.SelectMany(g => g.Enlaces).Select(e => e.Id).ToList();

        vistos.Should().OnlyHaveUniqueItems();
        vistos.Should().BeEquivalentTo(EnlacesVisiblesAntesDelReagrupado(rol));
    }

    [Theory]
    [InlineData(Roles.Cliente)]
    [InlineData("(sin rol)")]
    public void Sin_rol_de_menu_completo_no_se_ve_ningun_grupo(string rol)
    {
        CatalogoMenuLateral.Visibles(Contexto(rol)).Should().BeEmpty();
    }

    private static string[] EnlacesVisiblesAntesDelReagrupado(string rol)
    {
        var comunes = new List<string>
        {
            "dashboard",
            "empresas", "subcontratas", "trabajadores", "clientes", "centros", "documentos", "conectar-extension",
            "comunicaciones", "gestiones", "visitas", "vehiculos", "proyectos",
            "alertas", "calendario", "reportes",
        };
        if (rol != Roles.Consulta) comunes.AddRange(["mi-trabajo", "herramientas-pdf", "plantillas"]);
        // PR8: Incidencias vuelve a Operación (los cinco roles del menú completo) y Plantillas entra en Negocio (los cuatro de gestión documental).
        comunes.Add("incidencias");
        var administracionAmpliada = rol is Roles.Administrador or Roles.DireccionCae;
        if (administracionAmpliada) comunes.AddRange(["facturacion", "usuarios"]);
        // D-12: el Coordinador CAE llega a /usuarios (ya autorizado por rol) desde Control; no es un permiso nuevo.
        if (rol == Roles.CoordinadorCae) comunes.Add("usuarios-equipo");
        if (rol is Roles.Administrador or Roles.DireccionCae or Roles.CoordinadorCae) comunes.Add("vision-cartera");
        // «Cuadro de dirección» (id dashboard-ejecutivo): los roles que admite /direccion. «Indicadores de IA y BPO»: los de su página.
        if (rol is Roles.Administrador or Roles.DireccionCae or Roles.CoordinadorCae) comunes.Add("dashboard-ejecutivo");
        if (rol is Roles.Administrador or Roles.DireccionCae or Roles.Consulta) comunes.Add("indicadores-ia-bpo");
        if (rol == Roles.Administrador)
            comunes.AddRange(
                ["configuracion", "auditoria", "delegaciones", "estado-comercial", "conectores-cae"]);
        // La fila de Administrador del test lleva capacidad de plataforma (el enlace la exige).
        if (rol == Roles.Administrador) comunes.AddRange(["plataforma-administracion", "contactos-seguridad"]);
        return [.. comunes];
    }

    /// <summary>
    /// Un orden global guardado antes del cambio (lista plana con el orden previo del catálogo)
    /// no devuelve los enlaces movidos a su grupo anterior: el grupo lo fija el catálogo, dentro
    /// del grupo manda la posición relativa guardada, y no desaparece ni se duplica ningún enlace.
    /// </summary>
    [Fact]
    public void Un_orden_guardado_antiguo_coloca_los_enlaces_movidos_en_su_grupo_nuevo_sin_perder_ni_duplicar()
    {
        string[] gruposAntiguos = ["dashboards", "negocio", "operacion", "control", "administracion", "plataforma"];
        string[] enlacesAntiguos =
        [
            "dashboard", "vision-cartera", "solicitudes-cartera", "dashboard-ejecutivo",
            "empresas", "subcontratas", "trabajadores", "clientes", "centros", "documentos", "conectar-extension",
            "comunicaciones", "gestiones", "incidencias", "visitas", "vehiculos", "proyectos",
            "mi-trabajo", "alertas", "facturacion", "calendario", "reportes",
            "usuarios", "configuracion", "verificacion-dos-pasos",
            "delegaciones", "estado-comercial", "conectores-cae",
        ];
        var contexto = Contexto(Roles.Administrador, adminPlataforma: true);

        var visibles = CatalogoMenuLateral.Visibles(contexto, gruposAntiguos, enlacesAntiguos);

        Ids(visibles, "negocio").Should().Equal(
            ["empresas", "subcontratas", "trabajadores", "clientes", "centros", "documentos", "vehiculos", "proyectos", "plantillas"]);
        Ids(visibles, "operacion").Should().Equal(
            ["comunicaciones", "gestiones", "incidencias", "visitas", "mi-trabajo", "herramientas-pdf"]);
        Ids(visibles, "control").Should().Equal(
            ["conectar-extension", "alertas", "facturacion", "calendario", "reportes"]);

        var sinOrden = CatalogoMenuLateral.Visibles(contexto).SelectMany(g => g.Enlaces).Select(e => e.Id).ToList();
        var conOrden = visibles.SelectMany(g => g.Enlaces).Select(e => e.Id).ToList();
        conOrden.Should().OnlyHaveUniqueItems().And.BeEquivalentTo(sinOrden, "el orden nunca añade ni quita");
        conOrden.Should().HaveCount(sinOrden.Count);
    }

    // ------------------------------------------------------------ Validación de contratistas, lo primero del menú (Chris, 2026-12-19)

    private const string Valida = "inbound-validacion inbound-bitacora inbound-informacion-centro inbound-configuracion";

    /// <summary>Lo que se pinta: un grupo sin enlaces para ese rol no llega a la pantalla.</summary>
    private static List<CatalogoMenuLateral.GrupoVisible> Pintados(ContextoMenuLateral contexto, IReadOnlyList<string>? orden = null) =>
        CatalogoMenuLateral.Visibles(contexto, orden).Where(g => g.Enlaces.Count > 0).ToList();

    [Theory]
    [InlineData(Roles.Administrador, "inicio inbound inbound-config dashboards negocio operacion control administracion plataforma")]
    [InlineData(Roles.DireccionCae, "inicio inbound inbound-config dashboards negocio operacion control administracion")]
    [InlineData(Roles.CoordinadorCae, "inicio inbound inbound-config dashboards negocio operacion control")]
    [InlineData(Roles.GestorCae, "inicio inbound inbound-config negocio operacion control")]
    [InlineData(Roles.Consulta, "inicio inbound dashboards negocio operacion control")]
    [InlineData(Roles.ControlAcceso, "inbound-control-acceso")]
    public void Con_la_linea_Inbound_cada_rol_ve_Inicio_y_despues_la_Validacion_de_contratistas(string rol, string grupos)
    {
        var pintados = Pintados(Contexto(rol, lineaInbound: true));

        pintados.Select(g => g.Grupo.Id).Should().Equal(grupos.Split(' '));
        CatalogoMenuLateral.RotulosDeLinea(pintados).Values.Where(l => l != LineaMenu.SinLinea).Should()
            .Equal(rol == Roles.ControlAcceso ? Array.Empty<LineaMenu>() : new[] { LineaMenu.Inbound, LineaMenu.Outbound }, "cada rótulo sale una sola vez");
    }

    [Theory]
    [InlineData(Roles.Administrador, Valida, "inbound-reglas-aviso inbound-gobierno inbound-color-carne")]
    [InlineData(Roles.DireccionCae, Valida, "inbound-reglas-aviso inbound-color-carne")]
    [InlineData(Roles.CoordinadorCae, Valida, "inbound-reglas-aviso inbound-color-carne")]
    [InlineData(Roles.GestorCae, Valida, "inbound-reglas-aviso inbound-color-carne")]
    [InlineData(Roles.Consulta, Valida, "")]
    public void La_Validacion_de_contratistas_reune_la_configuracion_en_una_sola_entrada(string rol, string valida, string configuracion)
    {
        var enlaces = Pintados(Contexto(rol, lineaInbound: true)).ToDictionary(g => g.Grupo.Id, g => string.Join(' ', g.Enlaces.Select(e => e.Id)));

        enlaces["inbound"].Should().Be(valida);
        enlaces.GetValueOrDefault("inbound-config", "").Should().Be(configuracion);
        enlaces["inicio"].Should().Be("dashboard");
    }

    /// <summary>
    /// Un orden guardado antes de que Inicio tuviera grupo propio no lo nombra. Sin tratarlo, Inicio acabaría al final del menú,
    /// debajo de Plataforma. El resto del orden guardado manda sobre el del catálogo, también sobre el puesto de Valida.
    /// </summary>
    [Fact]
    public void Un_orden_guardado_sin_el_grupo_Inicio_lo_deja_justo_delante_de_Dashboards()
    {
        string[] guardado = ["control", "dashboards", "negocio", "operacion", "inbound", "inbound-config", "administracion", "plataforma"];

        Pintados(Contexto(Roles.Administrador, lineaInbound: true), guardado).Select(g => g.Grupo.Id).Should().Equal(
            ["control", "inicio", "dashboards", "negocio", "operacion", "inbound", "inbound-config", "administracion", "plataforma"]);
    }

    /// <summary>El orden completo que guardaba la pantalla antes de separar Inicio y mover Plantillas: los enlaces, concatenados por grupo.</summary>
    [Fact]
    public void Un_orden_antiguo_completo_conserva_sus_grupos_y_enlaces_con_Inicio_delante_de_Dashboards()
    {
        string[] grupos = ["dashboards", "negocio", "operacion", "control", "inbound", "inbound-control-acceso", "inbound-config", "inbound-tec",
            "administracion", "plataforma"];
        string[] enlaces = ["dashboard", "vision-cartera", "dashboard-ejecutivo", "indicadores-ia-bpo",
            "empresas", "subcontratas", "trabajadores", "clientes", "centros", "documentos", "plantillas", "vehiculos", "proyectos",
            "mi-trabajo", "comunicaciones", "gestiones", "visitas", "herramientas-pdf", "incidencias",
            "alertas", "calendario", "reportes", "facturacion", "conectar-extension", "usuarios-equipo",
            "inbound-contratos", "inbound-centros", "inbound-validacion", "inbound-bitacora", "inbound-informacion-centro", "inbound-control-acceso-centros",
            "inbound-plantillas", "inbound-reglas-aviso", "inbound-gobierno",
            "inbound-requerimientos", "inbound-mis-contratos-acceso", "inbound-quien-lee", "inbound-credenciales", "inbound-mis-ingresos",
            "usuarios", "configuracion", "auditoria",
            "plataforma-administracion", "delegaciones", "estado-comercial", "conectores-cae", "contactos-seguridad"];
        // Los tres apartados reunidos en «Configuración» ya no son enlaces: un orden guardado que los nombre se respeta en lo demás.
        enlaces.Except(["inbound-contratos", "inbound-centros", "inbound-plantillas"]).Should().BeEquivalentTo(
            CatalogoMenuLateral.Enlaces.Select(e => e.Id).Except(["inbound-configuracion", "inbound-color-carne"]), "el orden antiguo nombraba todos los demás");
        var contexto = Contexto(Roles.Administrador, lineaInbound: true);

        var visibles = CatalogoMenuLateral.Visibles(contexto, grupos, enlaces);

        visibles.Select(g => g.Grupo.Id).Should().Equal(
            "inicio", "dashboards", "negocio", "operacion", "control", "inbound", "inbound-config", "administracion", "plataforma");
        visibles.SelectMany(g => g.Enlaces).Select(e => e.Id).Should().Equal(
            "dashboard", "vision-cartera", "dashboard-ejecutivo", "indicadores-ia-bpo",
            "empresas", "subcontratas", "trabajadores", "clientes", "centros", "documentos", "plantillas", "vehiculos", "proyectos",
            "mi-trabajo", "comunicaciones", "gestiones", "visitas", "herramientas-pdf", "incidencias",
            "alertas", "calendario", "reportes", "facturacion", "conectar-extension",
            "inbound-validacion", "inbound-bitacora", "inbound-informacion-centro", "inbound-configuracion",
            "inbound-reglas-aviso", "inbound-gobierno", "inbound-color-carne",
            "usuarios", "configuracion", "auditoria",
            "delegaciones", "estado-comercial", "conectores-cae");
        Ids(visibles, "inicio").Should().Equal("dashboard");
        Ids(visibles, "inbound").Should().HaveCount(4).And.EndWith("inbound-configuracion");
    }

    [Theory]
    [InlineData("es-ES", "Inicio")]
    [InlineData("ca-ES", "Inici")]
    public void Inicio_se_rotula_en_el_idioma_activo_en_el_grupo_y_en_el_enlace(string cultura, string rotulo)
    {
        using var _ = new CulturaTemporal(cultura);
        using var servicios = new Microsoft.Extensions.DependencyInjection.ServiceCollection().AddLogging().AddLocalization().BuildServiceProvider();
        var textos = servicios.GetRequiredService<Microsoft.Extensions.Localization.IStringLocalizer<CaeManager.Web.Recursos.TextosComunes>>();

        CatalogoMenuLateral.Grupos.Single(g => g.Id == "inicio").TituloEn(textos).Should().Be(rotulo);
        CatalogoMenuLateral.Enlaces.Single(e => e.Id == "dashboard").RotuloEn(textos).Should().Be(rotulo);
    }

    [Fact]
    public void Un_orden_guardado_que_ya_nombra_Inicio_se_respeta()
    {
        Pintados(Contexto(Roles.Administrador), ["dashboards", "negocio", "inicio"]).Select(g => g.Grupo.Id).Should().Equal(
            ["dashboards", "negocio", "inicio", "operacion", "control", "administracion", "plataforma"]);
    }

    [Theory]
    [InlineData("", "")]
    [InlineData("control negocio", "control negocio")]
    [InlineData("dashboards inicio", "dashboards inicio")]
    [InlineData("control dashboards negocio dashboards", "control inicio dashboards negocio dashboards")]
    [InlineData("(nulo) dashboards", "(nulo) inicio dashboards")]
    public void El_orden_guardado_solo_gana_Inicio_si_nombra_Dashboards_y_aun_no_lo_nombra(string guardado, string esperado)
    {
        // La fila solo se valida al escribir: nulos y repetidos pueden llegar de una fila tocada a mano.
        static string[] Lista(string ids) =>
            ids.Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(id => id == "(nulo)" ? null! : id).ToArray();

        CatalogoMenuLateral.OrdenGuardadoDeGrupos(Lista(guardado)).Should().Equal(Lista(esperado));
        CatalogoMenuLateral.OrdenGuardadoDeGrupos(null).Should().BeNull();
    }

    /// <summary>
    /// Con cualquier lente de demo, quien ve «Reglas de aviso» ve también «Configuración», por la que se llega a los requisitos.
    /// </summary>
    [Theory]
    [InlineData(Roles.Administrador)]
    [InlineData(Roles.DireccionCae)]
    [InlineData(Roles.CoordinadorCae)]
    [InlineData(Roles.GestorCae)]
    [InlineData(Roles.Consulta)]
    public void Con_una_lente_de_demo_Configuracion_se_ve_cuando_se_ven_las_Reglas_de_aviso(string rol)
    {
        foreach (var vista in Enum.GetValues<CaeManager.Application.VistaDemo.VistaDemo>())
        {
            var contexto = Contexto(rol, lineaInbound: true) with { Vista = vista };
            var vistos = Pintados(contexto).SelectMany(g => g.Enlaces).Select(e => e.Id).ToList();

            if (vistos.Contains("inbound-reglas-aviso"))
                vistos.Should().Contain("inbound-configuracion", $"rol {rol}, lente {vista}");

            // El destino sigue al rol real: Consulta no gestiona documentos y entra por Contratos de acceso.
            if (vistos.Contains("inbound-configuracion"))
                CatalogoMenuLateral.Enlaces.Single(e => e.Id == "inbound-configuracion").RutaPara(contexto).Should().Be(
                    rol == Roles.Consulta ? "inbound/contratos" : "inbound/plantillas", $"rol {rol}, lente {vista}");
        }
    }
}
