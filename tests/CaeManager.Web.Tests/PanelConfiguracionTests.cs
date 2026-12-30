using System.Security.Claims;
using Bunit;
using CaeManager.Application.Inbound.Comercial.Queries.LineaInboundVigente;
using CaeManager.Web.Features.Inbound;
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
    private IRenderedComponent<PanelConfiguracion> Pintar(string ruta, string rol, ICurrentUserService? usuario = null, bool linea = true)
    {
        Services.AddLocalization();
        Services.AddSingleton<ILineaInboundVigente>(new Linea(linea));
        if (usuario is not null)
            Services.AddSingleton(usuario);
        Services.GetRequiredService<NavigationManager>().NavigateTo(ruta);
        var sesion = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Role, rol)], "prueba"));
        return Render<PanelConfiguracion>(p => p.AddCascadingValue(Task.FromResult(new AuthenticationState(sesion))));
    }

    private static string[] Apartados(IRenderedComponent<PanelConfiguracion> panel) =>
        panel.FindAll("a[data-pestana]").Select(a => a.GetAttribute("data-pestana")!).ToArray();

    [Fact]
    public async Task El_panel_del_Administrador_se_retira_y_vuelve_en_la_misma_sesion()
    {
        Services.AddLocalization();
        var linea = new Linea(true);
        Services.AddSingleton<ILineaInboundVigente>(linea);
        var navegacion = Services.GetRequiredService<NavigationManager>();
        navegacion.NavigateTo("inbound/contratos");
        var sesion = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Role, Roles.Administrador)], "prueba"));
        var panel = Render<PanelConfiguracion>(p => p.AddCascadingValue(Task.FromResult(new AuthenticationState(sesion))));
        Apartados(panel).Should().Contain("configuracion-contratos");
        linea.Retirada = true;
        await panel.InvokeAsync(() => navegacion.NavigateTo("inbound/plantillas"));
        panel.WaitForAssertion(() => Apartados(panel).Should().BeEmpty());
        linea.Retirada = false;
        await panel.InvokeAsync(() => navegacion.NavigateTo("inbound/contratos"));
        panel.WaitForAssertion(() => Apartados(panel).Should().Contain("configuracion-contratos"));
    }

    [Fact]
    public void Consulta_ve_sus_tres_apartados_y_se_marca_el_de_la_pantalla()
    {
        var panel = Pintar("inbound/centros", Roles.Consulta);

        Apartados(panel).Should().Equal("configuracion-contratos", "configuracion-centros", "configuracion-empresas-contratistas");
        panel.Find("a[aria-current=page]").GetAttribute("data-pestana").Should().Be("configuracion-centros");
    }

    [Theory]
    [InlineData("inbound/contratos/6f1d9c2e-0b7a-4a55-9d0e-2f6a3b1c8e01")]
    [InlineData("inbound/validacion")]
    [InlineData("inbound/centros/6f1d9c2e-0b7a-4a55-9d0e-2f6a3b1c8e01")]
    [InlineData("inbound/plantillas/6f1d9c2e-0b7a-4a55-9d0e-2f6a3b1c8e01/requisitos/6f1d9c2e-0b7a-4a55-9d0e-2f6a3b1c8e02/formulario")]
    public void No_se_pinta_en_una_ficha_ni_fuera_de_la_seccion(string ruta) =>
        Pintar(ruta, Roles.GestorCae).FindAll("[data-testid=panel-configuracion]").Should().BeEmpty();

    [Fact]
    public void Se_pinta_en_los_requisitos_de_una_plantilla_con_Requisitos_marcado()
    {
        var panel = Pintar("inbound/plantillas/6f1d9c2e-0b7a-4a55-9d0e-2f6a3b1c8e01/requisitos?anadir=true", Roles.GestorCae);

        panel.Find("a[aria-current=page]").GetAttribute("data-pestana").Should().Be("configuracion-requisitos");
    }

    [Theory]
    [InlineData(Roles.Consulta, true)]
    [InlineData(Roles.GestorCae, false)]
    public void En_los_requisitos_de_una_plantilla_no_hay_panel_sin_permiso_o_sin_linea_vigente(string rol, bool linea) =>
        Pintar("inbound/plantillas/6f1d9c2e-0b7a-4a55-9d0e-2f6a3b1c8e01/requisitos", rol, linea: linea)
            .FindAll("[data-testid=panel-configuracion]").Should().BeEmpty();

    [Fact]
    public void Con_papel_Inbound_no_ofrece_Usuarios_que_la_pantalla_denegaria() =>
        Apartados(Pintar("inbound/contratos", Roles.CoordinadorCae, new AdmisionDeDestinosTests.UsuarioInbound()))
            .Should().Equal("configuracion-requisitos", "configuracion-contratos", "configuracion-trabajadores", "configuracion-centros", "configuracion-empresas-contratistas");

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
        var primera = new TaskCompletionSource<PapelActivo>();
        var segunda = new TaskCompletionSource<PapelActivo>();
        var panel = Pintar("inbound/contratos", Roles.GestorCae, new UsuarioRetenido(primera.Task, segunda.Task));
        Services.GetRequiredService<NavigationManager>().NavigateTo("inbound/centros");

        await panel.InvokeAsync(() => segunda.SetResult(PapelActivo.Inbound));
        await panel.InvokeAsync(() => primera.SetResult(PapelActivo.Inbound));

        panel.WaitForAssertion(() =>
            panel.Find("a[aria-current=page]").GetAttribute("data-pestana").Should().Be("configuracion-centros"));
    }

    [Fact]
    public async Task Un_fallo_al_navegar_deja_la_pantalla_sin_panel_y_no_se_lleva_el_circuito()
    {
        var alertas = new AlertasContadas();
        Services.AddLocalization();
        Services.AddSingleton<IAlertaOperativa>(alertas);
        Services.GetRequiredService<NavigationManager>().NavigateTo("inbound/validacion");
        var fallido = Task.FromException<AuthenticationState>(new InvalidOperationException("sin sesión"));
        var panel = Render<PanelConfiguracion>(p => p.AddCascadingValue(fallido));

        await panel.InvokeAsync(() => Services.GetRequiredService<NavigationManager>().NavigateTo("inbound/centros"));

        panel.FindAll("[data-testid=panel-configuracion]").Should().BeEmpty();
        Renderer.UnhandledException.IsCompleted.Should().BeFalse();
        alertas.Capturadas.Should().ContainSingle().Which.Message.Should().Be("sin sesión");
    }

    private sealed class Linea(bool vigente) : ILineaInboundVigente
    {
        public bool Retirada { get; set; }
        public Task<bool> ConfiguracionRetiradaAsync(CancellationToken cancellationToken = default) => Task.FromResult(Retirada);
        public Task<bool> EstaVigenteAsync(CancellationToken cancellationToken = default) => Task.FromResult(vigente);
    }

    [Fact]
    public void Sin_la_linea_contratada_no_hay_panel() =>
        Pintar("inbound/contratos", Roles.GestorCae, linea: false).FindAll("[data-testid=panel-configuracion]").Should().BeEmpty();

    private sealed class AlertasContadas : IAlertaOperativa
    {
        public List<Exception> Capturadas { get; } = [];
        public void Emitir(string mensaje, NivelAlertaOperativa nivel) { }
        public void CapturarExcepcion(Exception excepcion) => Capturadas.Add(excepcion);
        public void DejarMigaDePan(string mensaje) { }
        public IDisposable IniciarAmbitoDeCaptura() => new Nada();
        private sealed class Nada : IDisposable { public void Dispose() { } }
    }

    private sealed class UsuarioRetenido(params Task<PapelActivo>[] papeles) : ICurrentUserService
    {
        private int _pedidos;

        // Cada consulta se retiene con su propia tarea; de sobra, repite la última.
        public Task<PapelActivo> ObtenerPapelActivoAsync() => papeles[Math.Min(_pedidos++, papeles.Length - 1)];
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
