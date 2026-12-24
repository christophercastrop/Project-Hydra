using System.Security.Claims;
using Bunit;
using CaeManager.Application.Common;
using CaeManager.Infrastructure.Identity;
using CaeManager.Web.Components.Layout;
using FluentAssertions;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace CaeManager.Web.Tests;

/// <summary>El panel lateral de «Configuración»: dónde se pinta, qué apartados ofrece y cuál marca.</summary>
public class PanelConfiguracionTests : BunitContext
{
    private IRenderedComponent<PanelConfiguracion> Pintar(string ruta, string rol, ICurrentUserService? usuario = null)
    {
        Services.AddLocalization();
        if (usuario is not null)
            Services.AddSingleton(usuario);
        Services.GetRequiredService<NavigationManager>().NavigateTo(ruta);
        var sesion = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Role, rol)], "prueba"));
        return Render<PanelConfiguracion>(p => p.AddCascadingValue(Task.FromResult(new AuthenticationState(sesion))));
    }

    private static string[] Apartados(IRenderedComponent<PanelConfiguracion> panel) =>
        panel.FindAll("a[data-pestana]").Select(a => a.GetAttribute("data-pestana")!).ToArray();

    [Fact]
    public void Consulta_ve_sus_dos_apartados_y_se_marca_el_de_la_pantalla()
    {
        var panel = Pintar("inbound/centros", Roles.Consulta);

        Apartados(panel).Should().Equal("configuracion-contratos", "configuracion-centros");
        panel.Find("a[aria-current=page]").GetAttribute("data-pestana").Should().Be("configuracion-centros");
    }

    [Theory]
    [InlineData("inbound/contratos/6f1d9c2e-0b7a-4a55-9d0e-2f6a3b1c8e01")]
    [InlineData("inbound/validacion")]
    public void No_se_pinta_en_una_ficha_ni_fuera_de_la_seccion(string ruta) =>
        Pintar(ruta, Roles.GestorCae).FindAll("[data-testid=panel-configuracion]").Should().BeEmpty();

    [Fact]
    public void Con_papel_Inbound_no_ofrece_Usuarios_que_la_pantalla_denegaria() =>
        Apartados(Pintar("inbound/contratos", Roles.CoordinadorCae, new AdmisionDeDestinosTests.UsuarioInbound()))
            .Should().Equal("configuracion-requisitos", "configuracion-contratos", "configuracion-centros");

    [Theory]
    [InlineData("clientes")]
    [InlineData("inbound/contratos/6f1d9c2e-0b7a-4a55-9d0e-2f6a3b1c8e01")]
    public void Fuera_de_la_seccion_con_panel_no_consulta_nada(string ruta)
    {
        var consultado = false;
        Services.AddSingleton<ICurrentUserService>(_ => { consultado = true; return new AdmisionDeDestinosTests.UsuarioInbound(); });

        Pintar(ruta, Roles.GestorCae);

        consultado.Should().BeFalse();
    }

    [Fact]
    public async Task Una_consulta_que_termina_tarde_no_pinta_el_panel_sobre_otra_pantalla()
    {
        var papel = new TaskCompletionSource<PapelActivo>();
        var panel = Pintar("inbound/contratos", Roles.GestorCae, new UsuarioRetenido(papel.Task));
        Services.GetRequiredService<NavigationManager>().NavigateTo("inbound/validacion");

        await panel.InvokeAsync(() => papel.SetResult(PapelActivo.Inbound));

        panel.FindAll("[data-testid=panel-configuracion]").Should().BeEmpty();
    }

    [Fact]
    public async Task Con_dos_consultas_en_vuelo_queda_el_apartado_de_la_ultima_navegacion()
    {
        var papel = new TaskCompletionSource<PapelActivo>();
        var panel = Pintar("inbound/contratos", Roles.GestorCae, new UsuarioRetenido(papel.Task));
        Services.GetRequiredService<NavigationManager>().NavigateTo("inbound/centros");

        await panel.InvokeAsync(() => papel.SetResult(PapelActivo.Inbound));

        panel.WaitForAssertion(() =>
            panel.Find("a[aria-current=page]").GetAttribute("data-pestana").Should().Be("configuracion-centros"));
    }

    [Fact]
    public async Task Un_fallo_al_navegar_deja_la_pantalla_sin_panel_y_no_se_lleva_el_circuito()
    {
        Services.AddLocalization();
        Services.GetRequiredService<NavigationManager>().NavigateTo("inbound/validacion");
        var fallido = Task.FromException<AuthenticationState>(new InvalidOperationException("sin sesión"));
        var panel = Render<PanelConfiguracion>(p => p.AddCascadingValue(fallido));

        await panel.InvokeAsync(() => Services.GetRequiredService<NavigationManager>().NavigateTo("inbound/centros"));

        panel.FindAll("[data-testid=panel-configuracion]").Should().BeEmpty();
        Renderer.UnhandledException.IsCompleted.Should().BeFalse();
    }

    private sealed class UsuarioRetenido(Task<PapelActivo> papel) : ICurrentUserService
    {
        public Task<PapelActivo> ObtenerPapelActivoAsync() => papel;
        public Task<Guid?> ObtenerUsuarioActualIdAsync() => Task.FromResult<Guid?>(null);
        public Task<string?> ObtenerRolEfectivoAsync() => Task.FromResult<string?>(null);
        public Task<string?> ObtenerRolOrigenAsync() => ObtenerRolEfectivoAsync();
        public Task<Guid?> ObtenerTenantOrigenIdAsync() => Task.FromResult<Guid?>(null);
        public Task<bool> TieneDobleFactorActivoAsync() => Task.FromResult(true);
    }

    [Fact]
    public void Sigue_a_la_navegacion()
    {
        var panel = Pintar("inbound/validacion", Roles.GestorCae);

        Services.GetRequiredService<NavigationManager>().NavigateTo("inbound/plantillas");

        panel.WaitForAssertion(() =>
            panel.Find("a[aria-current=page]").GetAttribute("data-pestana").Should().Be("configuracion-requisitos"));
    }
}
