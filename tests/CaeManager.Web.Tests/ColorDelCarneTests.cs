using System.Text.RegularExpressions;
using Bunit;
using CaeManager.Application.Common;
using CaeManager.Application.Inbound.AccesoFisico.PlantillasCredencial;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.AccesoFisico;
using CaeManager.Infrastructure.Identity;
using CaeManager.Web.Components.DesignSystem;
using CaeManager.Web.Features.Inbound;
using CaeManager.Web.Features.Inbound.Configuracion.DisenoCarne;
using FluentAssertions;
using MediatR;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;

namespace CaeManager.Web.Tests;

/// <summary>Elegir el color del carné: los seis de la lista, qué se guarda y qué se ve ante cada error del Command.</summary>
public class ColorDelCarneTests : BunitContext
{
    private static readonly Guid Version = Guid.Parse("00000000-0000-0000-0000-0000000000c1");
    private static readonly Guid VersionNueva = Guid.Parse("00000000-0000-0000-0000-0000000000c2");

    private readonly MediadorPorFuncion _mediador;
    private Func<PlantillaCredencialDto?> _leer = () => Plantilla(ColorCarne.Vino, Version);
    private Func<CambiarColorCarneCommand, Result> _guardar = _ => Result.Exito();

    public ColorDelCarneTests()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        Services.AddLocalization();
        Services.AddScoped<ToastService>();
        _mediador = new MediadorPorFuncion(p => p is CambiarColorCarneCommand cambio ? _guardar(cambio) : _leer());
        Services.AddScoped<IMediator>(_ => _mediador);
    }

    private static PlantillaCredencialDto Plantilla(ColorCarne color, Guid? version) =>
        new([], [], null, version is null, null, version, color);

    private IRenderedComponent<ColorDelCarne> Pintar(string rol = Roles.Administrador)
    {
        this.ConRolDeEscritura(rol);
        return Render<ColorDelCarne>();
    }

    private static AngleSharp.Dom.IElement? BotonGuardar(IRenderedComponent<ColorDelCarne> cut, string texto = "Guardar color") =>
        cut.FindAll("button").SingleOrDefault(b => b.TextContent.Trim() == texto);

    private static string? ColorElegido(IRenderedComponent<ColorDelCarne> cut) =>
        cut.FindAll("input[type=radio]").Single(r => r.HasAttribute("checked")).GetAttribute("value");

    private IEnumerable<CambiarColorCarneCommand> Guardados => _mediador.Enviadas.OfType<CambiarColorCarneCommand>();

    [Theory]
    [InlineData("es-ES", "Elige un color", "Por defecto", "Azul", "Petróleo", "Ciruela", "Pizarra", "Vino", "Café")]
    [InlineData("ca-ES", "Tria un color", "Per defecte", "Blau", "Petroli", "Pruna", "Pissarra", "Vi", "Cafè")]
    public void Ofrece_los_seis_colores_con_su_nombre_escrito_y_uno_marcado(string cultura, string leyenda, string porDefecto, params string[] nombres)
    {
        using var _ = new CulturaTemporal(cultura);

        var cut = Pintar();

        cut.Find("fieldset legend").TextContent.Should().Be(leyenda);
        cut.FindAll("fieldset label > span").Select(s => s.TextContent.Trim()).Should().Equal(nombres);
        cut.FindAll("fieldset label").Select(l => l.QuerySelector("small")?.TextContent).Should().Equal(porDefecto, null, null, null, null, null);
        var radios = cut.FindAll("fieldset label input[type=radio]");
        radios.Select(r => r.GetAttribute("value")).Should().Equal(Enum.GetNames<ColorCarne>());
        radios.Select(r => r.GetAttribute("name")).Distinct().Should().ContainSingle("con un solo grupo las flechas cambian de opción");
        ColorElegido(cut).Should().Be(nameof(ColorCarne.Vino));
    }

    [Fact]
    public void La_muestra_cambia_con_el_color_elegido_y_no_guarda_nada()
    {
        var cut = Pintar();
        cut.Find("svg.muestra").GetAttribute("aria-label").Should().Be("Muestra del carné en color Vino, con datos inventados");

        cut.Find("input[value=Petroleo]").Change("Petroleo");

        var muestra = cut.Find("svg.muestra");
        muestra.GetAttribute("aria-label").Should().Contain("Petróleo");
        muestra.OuterHtml.Should().Contain(TonosCarne.De(ColorCarne.Petroleo).Fuerte).And.Contain(TonosCarne.De(ColorCarne.Petroleo).Claro)
            .And.NotContain(TonosCarne.De(ColorCarne.Vino).Fuerte);
        cut.Find("figcaption").TextContent.Should().Contain("datos inventados");
        Guardados.Should().BeEmpty();
    }

    [Fact]
    public void Guardar_manda_el_color_con_la_version_leida_y_el_siguiente_cambio_usa_la_nueva()
    {
        _guardar = c =>
        {
            _leer = () => Plantilla(c.Color, VersionNueva);
            return Result.Exito();
        };
        var cut = Pintar();

        cut.Find("input[value=Cafe]").Change("Cafe");
        BotonGuardar(cut)!.Click();
        cut.WaitForAssertion(() => ColorElegido(cut).Should().Be("Cafe"));
        cut.Find("input[value=Azul]").Change("Azul");
        BotonGuardar(cut)!.Click();

        cut.WaitForAssertion(() => Guardados.Should().Equal(
            new CambiarColorCarneCommand(ColorCarne.Cafe, Version), new CambiarColorCarneCommand(ColorCarne.Azul, VersionNueva)));
        cut.FindAll("[role=alert]").Should().BeEmpty();
    }

    [Fact]
    public void Sin_diseno_guardado_sale_azul_y_se_guarda_sin_version()
    {
        _leer = () => Plantilla(ColorCarne.Azul, null);
        var cut = Pintar();
        ColorElegido(cut).Should().Be("Azul");

        cut.Find("input[value=Pizarra]").Change("Pizarra");
        BotonGuardar(cut)!.Click();

        cut.WaitForAssertion(() => Guardados.Should().Equal(new CambiarColorCarneCommand(ColorCarne.Pizarra, null)));
    }

    public static TheoryData<string> ErroresDePermiso =>
        new() { PlantillaCredencialErrores.SinAlcance.Codigo, AutorizacionInboundErrores.SinCapacidad.Codigo };

    [Theory]
    [MemberData(nameof(ErroresDePermiso))]
    public void Sin_permiso_queda_en_solo_lectura_con_el_color_guardado_y_sin_boton(string codigo)
    {
        _guardar = _ => Result.Fallo(Error.Crear(codigo, "x"));
        var cut = Pintar();

        cut.Find("input[value=Cafe]").Change("Cafe");
        BotonGuardar(cut)!.Click();

        cut.WaitForAssertion(() => cut.Find("[data-pieza=solo-lectura]").TextContent.Should().StartWith("Solo lectura"));
        BotonGuardar(cut).Should().BeNull();
        cut.Find("fieldset").HasAttribute("disabled").Should().BeTrue();
        ColorElegido(cut).Should().Be(nameof(ColorCarne.Vino), "no se queda marcado un color que no se ha guardado");
    }

    [Fact]
    public void Con_el_rol_Consulta_no_hay_boton_y_se_dice_que_es_solo_lectura()
    {
        var cut = Pintar(Roles.Consulta);

        cut.Find("[data-pieza=solo-lectura]");
        BotonGuardar(cut).Should().BeNull();
        cut.Find("fieldset").HasAttribute("disabled").Should().BeTrue();
    }

    public static TheoryData<string> ErroresDeConflicto =>
        new() { PlantillaCredencialErrores.Conflicto.Codigo, ConcurrenciaOptimista.CodigoConflicto };

    [Theory]
    [MemberData(nameof(ErroresDeConflicto))]
    public void Con_conflicto_no_se_guarda_hasta_cargar_el_diseno_actual(string codigo)
    {
        _guardar = _ => Result.Fallo(Error.Crear(codigo, "x"));
        var cut = Pintar();
        BotonGuardar(cut)!.GetAttribute("aria-disabled").Should().Be("false");

        cut.Find("input[value=Cafe]").Change("Cafe");
        BotonGuardar(cut)!.Click();
        cut.WaitForAssertion(() => cut.Find("[role=alert]").TextContent.Should().StartWith("Otra persona ha cambiado el diseño"));
        BotonGuardar(cut)!.GetAttribute("aria-disabled").Should().Be("true");
        BotonGuardar(cut)!.Click();
        Guardados.Should().ContainSingle("con el conflicto abierto el botón no manda nada");

        _guardar = _ => Result.Exito();
        _leer = () => Plantilla(ColorCarne.Ciruela, VersionNueva);
        BotonGuardar(cut, "Cargar diseño actual")!.Click();

        cut.WaitForAssertion(() => ColorElegido(cut).Should().Be("Ciruela"));
        cut.FindAll("[role=alert]").Should().BeEmpty();
        BotonGuardar(cut)!.GetAttribute("aria-disabled").Should().Be("false");
        BotonGuardar(cut, "Cargar diseño actual").Should().BeNull();
        BotonGuardar(cut)!.Click();
        cut.WaitForAssertion(() => Guardados.Last().Should().Be(new CambiarColorCarneCommand(ColorCarne.Ciruela, VersionNueva)));
    }

    [Fact]
    public void Otro_error_se_dice_sin_ensenar_el_mensaje_interno_y_deja_reintentar()
    {
        _guardar = _ => Result.Fallo(PlantillaCredencialErrores.Invalida("detalle interno"));
        var cut = Pintar();

        BotonGuardar(cut)!.Click();

        cut.WaitForAssertion(() => cut.Find("[role=alert]").TextContent.Should().Be("No se ha podido guardar el color. Inténtalo de nuevo."));
        cut.Markup.Should().NotContain("detalle interno");
        BotonGuardar(cut)!.GetAttribute("aria-disabled").Should().Be("false");
    }

    [Fact]
    public void Si_la_lectura_no_devuelve_diseno_no_se_ofrece_elegir()
    {
        _leer = () => null;

        var cut = Pintar();

        cut.Markup.Should().Contain("El color del carné no está disponible");
        cut.FindAll("input, svg.muestra").Should().BeEmpty();
        BotonGuardar(cut).Should().BeNull();
    }

    [Fact]
    public void Si_falla_la_carga_se_puede_reintentar()
    {
        _leer = () => throw new InvalidOperationException("x");
        var cut = Pintar();
        cut.Markup.Should().Contain("No se ha podido cargar el color");

        _leer = () => Plantilla(ColorCarne.Azul, null);
        BotonGuardar(cut, "Reintentar")!.Click();

        cut.WaitForAssertion(() => cut.FindAll("input[type=radio]").Should().HaveCount(6));
    }

    [Theory]
    [InlineData("es-ES")]
    [InlineData("ca-ES")]
    public void La_pantalla_no_ensena_jerga_interna(string cultura)
    {
        using var _ = new CulturaTemporal(cultura);

        var cut = Pintar();

        var visible = string.Join(" | ", cut.Nodes.Select(n => n.TextContent))
            + string.Join(" | ", cut.FindAll("[aria-label]").Select(e => e.GetAttribute("aria-label")));
        Regex.Matches(visible, @"Inbound|Outbound|\bTenant\b|\bTCE\b|\bTEC\b|Petroleo|\bCafe\b|ColorAzul|MuestraNombre|MuestraEtiqueta")
            .Select(m => m.Value).Should().BeEmpty();
    }

    [Fact]
    public void El_enlace_del_menu_coincide_con_los_roles_de_la_pagina()
    {
        var roles = typeof(ColorDelCarne).GetCustomAttributes(typeof(AuthorizeAttribute), true).Cast<AuthorizeAttribute>().Single().Roles!.Split(',');
        typeof(ColorDelCarne).GetCustomAttributes(typeof(RouteAttribute), true).Cast<RouteAttribute>().Single().Template
            .Should().Be("/inbound/color-carne");

        foreach (var rol in new[] { Roles.Administrador, Roles.DireccionCae, Roles.CoordinadorCae, Roles.GestorCae, Roles.Consulta })
        {
            var contexto = new CaeManager.Web.Components.Layout.ContextoMenuLateral(
                new System.Security.Claims.ClaimsPrincipal(new System.Security.Claims.ClaimsIdentity(
                    [new System.Security.Claims.Claim(System.Security.Claims.ClaimTypes.Role, rol)], "prueba")),
                null, true, false, CaeManager.Domain.Tenants.PerfilVocabularioTenant.Consultora, false, LineaInboundVigente: true);
            CaeManager.Web.Components.Layout.CatalogoMenuLateral.Visibles(contexto).SelectMany(g => g.Enlaces)
                .Any(e => e.Ruta == "inbound/color-carne").Should().Be(roles.Contains(rol), rol);
        }
    }
}
