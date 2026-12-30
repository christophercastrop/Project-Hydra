using System.Reflection;
using System.Security.Claims;
using CaeManager.Domain.Tenants;
using CaeManager.Infrastructure.Identity;
using CaeManager.Web.Components.Layout;
using CaeManager.Web.Features.Inbound.AccesoFisico.Pages;
using CaeManager.Web.Features.Inbound.ContratosAcceso.Pages;
using CaeManager.Web.Features.Inbound.ControlAcceso.Pages;
using CaeManager.Web.Features.Inbound.Validacion.Pages;
using FluentAssertions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Components;

namespace CaeManager.Web.Tests;

/// <summary>
/// AF-01 y AF-07: el rol «Control de acceso» (portería del Tenant TCE) solo entra en «Mis Centros» y en la portería de un Centro,
/// que se abre desde «Mis Centros» y no desde el menú. Las demás páginas de Inbound lo deniegan
/// (403 por <c>[Authorize(Roles)]</c>: contratos, validación y todo lo demás bajo <c>/inbound</c>), y su menú es un único grupo con
/// un único enlace.
/// </summary>
public class ControlAccesoMenuYAutorizacionTests
{
    [Fact]
    public void La_cobertura_retira_solo_las_entradas_de_configuracion_al_Administrador_del_Tenant_propietario()
    {
        var antes = Contexto(Roles.Administrador);
        var despues = antes with { ConfiguracionRetirada = true };
        var rutas = CatalogoMenuLateral.Visibles(despues).SelectMany(g => g.Enlaces).Select(e => e.Ruta).ToList();
        rutas.Should().Contain(RutaBitacora);
        foreach (var ruta in new[] { "inbound/plantillas", "inbound/gobierno", "inbound/reglas-aviso" })
        {
            CatalogoMenuLateral.Visibles(antes).SelectMany(g => g.Enlaces).Select(e => e.Ruta).Should().Contain(ruta);
            rutas.Should().NotContain(ruta);
        }
    }

    private const string Ruta = "inbound/control-acceso";

    private static ContextoMenuLateral Contexto(string rol, bool lineaInbound = true) => new(
        new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Role, rol)], "prueba")),
        null, true, false, PerfilVocabularioTenant.Consultora, false,
        LineaInboundVigente: lineaInbound);

    private static string[] RolesDe(Type pagina) =>
        pagina.GetCustomAttributes(typeof(AuthorizeAttribute), true).Cast<AuthorizeAttribute>()
            .SelectMany(a => (a.Roles ?? string.Empty).Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
            .ToArray();

    [Theory]
    [InlineData(typeof(ContratosAccesoLista))]
    [InlineData(typeof(DocumentosPorValidar))]
    public void El_rol_de_control_de_acceso_recibe_403_en_contratos_y_en_validacion(Type pagina)
    {
        pagina.GetCustomAttributes(typeof(AuthorizeAttribute), true).Should().NotBeEmpty($"{pagina.Name} exige autorización");
        RolesDe(pagina).Should().NotBeEmpty($"{pagina.Name} lista sus roles: un [Authorize] sin roles admitiría a cualquier sesión")
            .And.NotContain(Roles.ControlAcceso);
    }

    [Fact]
    public void Ninguna_pagina_de_Inbound_salvo_Mis_Centros_y_la_porteria_admite_al_rol_de_control_de_acceso()
    {
        var paginas = typeof(MisCentrosControlAcceso).Assembly.GetTypes()
            .Where(t => typeof(IComponent).IsAssignableFrom(t)
                        && t.Namespace is { } ns && ns.StartsWith("CaeManager.Web.Features.Inbound", StringComparison.Ordinal)
                        && t.GetCustomAttributes<RouteAttribute>(true).Any(r => r.Template.StartsWith("/inbound/", StringComparison.Ordinal))
                        && t != typeof(MisCentrosControlAcceso) && t != typeof(PorteriaCentro) && t != typeof(PresentesEnPorteria))
            .ToList();

        paginas.Should().NotBeEmpty();
        foreach (var pagina in paginas)
        {
            var autorizados = pagina.GetCustomAttributes(typeof(AuthorizeAttribute), true).Cast<AuthorizeAttribute>().ToList();
            // Las pantallas de Plataforma se autorizan por política, no por rol: tampoco admiten el rol de negocio.
            autorizados.Should().NotBeEmpty($"{pagina.Name} no puede quedar sin [Authorize]");
            autorizados.Where(a => !string.IsNullOrEmpty(a.Roles) || !string.IsNullOrEmpty(a.Policy)).Should().NotBeEmpty(
                $"{pagina.Name}: un [Authorize] sin roles ni política admite al rol de control de acceso");
            RolesDe(pagina).Should().NotContain(Roles.ControlAcceso, pagina.Name);
        }
    }

    [Fact]
    public void Mis_Centros_solo_admite_al_rol_de_control_de_acceso()
    {
        RolesDe(typeof(MisCentrosControlAcceso)).Should().Equal(Roles.ControlAcceso);
        typeof(MisCentrosControlAcceso).GetCustomAttributes<RouteAttribute>(true).Select(r => r.Template)
            .Should().Contain("/" + Ruta, "el enlace del menú lleva a una página que existe");
    }

    [Fact]
    public void La_porteria_solo_admite_al_rol_de_control_de_acceso_y_cuelga_de_un_Centro()
    {
        RolesDe(typeof(PorteriaCentro)).Should().Equal(Roles.ControlAcceso);
        typeof(PorteriaCentro).GetCustomAttributes<RouteAttribute>(true).Select(r => r.Template)
            .Should().Equal("/inbound/porteria/{CentroId:guid}");
    }

    [Fact]
    public void Quien_esta_dentro_solo_admite_al_rol_de_control_de_acceso_y_cuelga_de_la_porteria()
    {
        RolesDe(typeof(PresentesEnPorteria)).Should().Equal(Roles.ControlAcceso);
        typeof(PresentesEnPorteria).GetCustomAttributes<RouteAttribute>(true).Select(r => r.Template)
            .Should().Equal("/inbound/porteria/{CentroId:guid}/dentro");
    }

    [Fact]
    public void El_menu_del_rol_es_un_unico_grupo_con_un_unico_enlace()
    {
        var visibles = CatalogoMenuLateral.Visibles(Contexto(Roles.ControlAcceso));

        var grupo = visibles.Should().ContainSingle().Which;
        grupo.Grupo.Id.Should().Be("inbound-control-acceso");
        grupo.Enlaces.Should().ContainSingle().Which.Ruta.Should().Be(Ruta);
    }

    [Fact]
    public void Sin_la_linea_Inbound_vigente_el_rol_no_ve_ningun_grupo()
    {
        CatalogoMenuLateral.Visibles(Contexto(Roles.ControlAcceso, lineaInbound: false)).Should().BeEmpty();
    }

    private const string RutaBitacora = "inbound/bitacora";

    // AF-08b: la bitácora de ingresos es del Tenant TCE con LeerInbound (roles de gestión y Consulta) y con la línea Inbound vigente.
    [Theory]
    [InlineData(Roles.Administrador)]
    [InlineData(Roles.DireccionCae)]
    [InlineData(Roles.CoordinadorCae)]
    [InlineData(Roles.GestorCae)]
    [InlineData(Roles.Consulta)]
    public void La_bitacora_de_ingresos_se_ofrece_a_los_roles_con_LeerInbound_cuando_la_linea_Inbound_esta_vigente(string rol)
    {
        CatalogoMenuLateral.Visibles(Contexto(rol)).Single(g => g.Grupo.Id == "inbound").Enlaces.Select(e => e.Ruta).Should().Contain(RutaBitacora);
        CatalogoMenuLateral.Visibles(Contexto(rol, lineaInbound: false)).SelectMany(g => g.Enlaces).Select(e => e.Ruta)
            .Should().NotContain(RutaBitacora, "sin la línea Inbound vigente no hay grupo");
    }

    [Theory]
    [InlineData(Roles.ControlAcceso)]
    [InlineData(Roles.Cliente)]
    public void La_bitacora_de_ingresos_no_se_ofrece_al_rol_de_control_de_acceso_ni_al_de_Cliente(string rol)
    {
        CatalogoMenuLateral.Visibles(Contexto(rol)).SelectMany(g => g.Enlaces).Select(e => e.Ruta).Should().NotContain(RutaBitacora);
    }

    [Fact]
    public void La_bitacora_de_ingresos_es_una_pagina_que_existe_y_la_sirve_el_menu_del_Tenant_TCE()
    {
        typeof(BitacoraIngresos).GetCustomAttributes<RouteAttribute>(true).Select(r => r.Template).Should().Contain("/" + RutaBitacora);
        var enlace = CatalogoMenuLateral.Visibles(Contexto(Roles.GestorCae)).SelectMany(g => g.Enlaces).Single(e => e.Ruta == RutaBitacora);
        enlace.ClaveRotulo.Should().Be("MenuInboundBitacora");
    }

    // El menú y la página dicen lo mismo: con la línea Inbound vigente, el enlace se ofrece a un rol si y solo si la página lo
    // admite. Recorre todos los roles, también los que no deben verla (control de acceso y Cliente).
    [Fact]
    public void El_menu_ofrece_la_bitacora_exactamente_a_los_roles_que_la_pagina_admite()
    {
        var admitidos = RolesDe(typeof(BitacoraIngresos));
        admitidos.Should().NotBeEmpty();

        foreach (var rol in Roles.Todos)
        {
            var ofrecida = CatalogoMenuLateral.Visibles(Contexto(rol)).SelectMany(g => g.Enlaces).Any(e => e.Ruta == RutaBitacora);
            ofrecida.Should().Be(admitidos.Contains(rol), $"el menú y la página de la bitácora coinciden para {rol}");
        }
    }

    // La bitácora es del Tenant TCE (la línea Inbound del Producto Contratado). Un Tenant TEC participante sin esa línea solo tiene
    // «Mis Clientes» y no la ve; un Tenant que es a la vez TCE y TEC la ve en el grupo del Tenant TCE, no en el del Tenant TEC.
    [Fact]
    public void La_bitacora_no_se_ofrece_al_Tenant_TEC_sin_la_linea_Inbound_y_cuelga_solo_del_grupo_del_Tenant_TCE()
    {
        static ContextoMenuLateral TenantTec(bool lineaInbound) => new(
            new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Role, Roles.Administrador)], "prueba")),
            null, true, false, PerfilVocabularioTenant.Consultora, false,
            LineaInboundVigente: lineaInbound, EsTenantTecInbound: true);

        var soloTec = CatalogoMenuLateral.Visibles(TenantTec(lineaInbound: false));
        soloTec.Select(g => g.Grupo.Id).Should().Contain("inbound-tec", "el contexto es de verdad el de un Tenant TEC participante");
        soloTec.SelectMany(g => g.Enlaces).Select(e => e.Ruta).Should().NotContain(RutaBitacora);

        CatalogoMenuLateral.Visibles(TenantTec(lineaInbound: true))
            .Where(g => g.Enlaces.Any(e => e.Ruta == RutaBitacora)).Select(g => g.Grupo.Id)
            .Should().Equal(["inbound"], "la bitácora cuelga del grupo del Tenant TCE");
    }

    [Theory]
    [InlineData(Roles.Administrador)]
    [InlineData(Roles.DireccionCae)]
    [InlineData(Roles.CoordinadorCae)]
    [InlineData(Roles.GestorCae)]
    [InlineData(Roles.Consulta)]
    [InlineData(Roles.Cliente)]
    public void El_grupo_de_control_de_acceso_es_solo_del_rol_de_control_de_acceso(string rol)
    {
        CatalogoMenuLateral.Visibles(Contexto(rol)).SelectMany(g => g.Enlaces).Select(e => e.Ruta).Should().NotContain(Ruta);
    }
}
