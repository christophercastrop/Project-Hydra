using AngleSharp.Dom;
using Bunit;
using CaeManager.Application.Centros.Queries.ObtenerCentrosParaSelector;
using CaeManager.Application.Common;
using CaeManager.Application.Configuracion.Commands.GuardarFiltro;
using CaeManager.Application.Configuracion.Commands.GuardarVistaRecordada;
using CaeManager.Application.Configuracion.Queries;
using CaeManager.Application.Incidencias.Queries.ObtenerIncidencias;
using CaeManager.Domain.Incidencias;
using CaeManager.Web.Components.DesignSystem;
using CaeManager.Web.Components.Workspace;
using CaeManager.Web.Features.Incidencias.Pages;
using FluentAssertions;
using MediatR;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;

namespace CaeManager.Web.Tests;

/// <summary>Filtros Tipo, Gravedad y Centro: se mira la consulta que sale, los chips y la URL.</summary>
public partial class IncidenciasGen2Tests
{
    private static readonly Guid CentroNorte = Guid.Parse("cccccccc-0000-0000-0000-000000000001");
    private static readonly Guid CentroSur = Guid.Parse("cccccccc-0000-0000-0000-000000000002");

    private static MediadorControlado ConCentros() => new()
    {
        CentrosSelector =
        [
            new CentroSelectorDto(CentroNorte, "Nave Norte", "Cliente Uno", "Empresa Uno"),
            new CentroSelectorDto(CentroSur, "Nave Sur", "Cliente Uno", "Empresa Uno"),
        ],
    };

    private IRenderedComponent<Incidencias> RenderizarEn(MediadorControlado mediador, string url)
    {
        Services.AddScoped<IMediator>(_ => mediador);
        Services.AddScoped<ToastService>();
        Services.AddScoped<ContextWorkspaceService>();
        Services.AddScoped<ICurrentUserService, UsuarioActualFalso>();
        Services.GetRequiredService<NavigationManager>().NavigateTo(url);
        return Render<Incidencias>();
    }

    private static IElement Pastilla(IRenderedComponent<Incidencias> cut, string etiqueta) =>
        cut.FindAll(".barra-filtros-pastillas .menu-acciones-disparador-pastilla")
            .Single(b => b.GetAttribute("aria-label") is { } nombre
                && (nombre == etiqueta || nombre.StartsWith(etiqueta + ": ", StringComparison.Ordinal)));

    private static async Task ElegirEnLaPastilla(IRenderedComponent<Incidencias> cut, string etiqueta, string opcion)
    {
        await Pastilla(cut, etiqueta).ClickAsync(new MouseEventArgs());
        await cut.FindAll(".barra-filtros-pastillas [role=menuitemradio]")
            .Single(i => i.TextContent.Trim() == opcion).ClickAsync(new MouseEventArgs());
    }

    private string Url() => Services.GetRequiredService<NavigationManager>().Uri;

    [Theory]
    [InlineData("Tipo", "Incumplimiento", "tipo=Incumplimiento", "Tipo: Incumplimiento")]
    [InlineData("Gravedad", "Muy grave", "gravedad=MuyGrave", "Gravedad: Muy grave")]
    [InlineData("Centro", "Nave Sur (Cliente Uno — Empresa Uno)", "centro=cccccccc-0000-0000-0000-000000000002", "Centro: Nave Sur (Cliente Uno — Empresa Uno)")]
    public async Task Elegir_en_una_pastilla_filtra_la_consulta_la_URL_y_deja_su_chip(
        string pastilla, string opcion, string enUrl, string chip)
    {
        var mediador = ConCentros();
        var cut = RenderizarEn(mediador, "incidencias");

        await ElegirEnLaPastilla(cut, pastilla, opcion);

        var consulta = mediador.Consultas.Last();
        (consulta.Tipo, consulta.Gravedad, consulta.CentroId).Should().Be(pastilla switch
        {
            "Tipo" => (TipoIncidencia.Incumplimiento, (GravedadIncidencia?)null, (Guid?)null),
            "Gravedad" => ((TipoIncidencia?)null, GravedadIncidencia.MuyGrave, (Guid?)null),
            _ => ((TipoIncidencia?)null, (GravedadIncidencia?)null, CentroSur),
        });
        Url().Should().Contain(enUrl);
        cut.Markup.Should().Contain(chip);
        cut.Markup.Should().Contain("Ninguna incidencia con estos filtros", "un cero con filtro no es «todavía no hay»");
    }

    [Fact]
    public async Task Los_tres_filtros_llegan_desde_la_URL_y_Limpiar_todo_los_quita()
    {
        var mediador = ConCentros();
        var cut = RenderizarEn(mediador, $"incidencias?tipo=Accidente&gravedad=Grave&centro={CentroNorte}");

        var inicial = mediador.Consultas.First();
        (inicial.Tipo, inicial.Gravedad, inicial.CentroId).Should()
            .Be((TipoIncidencia.Accidente, GravedadIncidencia.Grave, CentroNorte));
        cut.Markup.Should().Contain("Centro: Nave Norte");

        await cut.Find(".estado-vacio button").ClickAsync(new MouseEventArgs());

        var ultima = mediador.Consultas.Last();
        (ultima.Tipo, ultima.Gravedad, ultima.CentroId).Should().Be(((TipoIncidencia?)null, (GravedadIncidencia?)null, (Guid?)null));
        Url().Should().NotContain("tipo=").And.NotContain("gravedad=").And.NotContain("centro=");
    }

    private string UrlConLosTres() => $"incidencias?tipo=Accidente&gravedad=Grave&centro={CentroNorte}";

    private static (TipoIncidencia?, GravedadIncidencia?, Guid?) Filtros(ObtenerIncidenciasQuery consulta) =>
        (consulta.Tipo, consulta.Gravedad, consulta.CentroId);

    private static readonly (TipoIncidencia?, GravedadIncidencia?, Guid?) LosTres =
        (TipoIncidencia.Accidente, GravedadIncidencia.Grave, CentroNorte);

    private static string JsonConLosTres() =>
        $$"""{"tipo":"Accidente","gravedad":"Grave","centro":"{{CentroNorte}}"}""";

    [Theory]
    [InlineData("Quitar el filtro de tipo", "tipo=")]
    [InlineData("Quitar el filtro de gravedad", "gravedad=")]
    [InlineData("Quitar el filtro de centro", "centro=")]
    public async Task Quitar_un_chip_quita_solo_su_filtro(string nombreDelBoton, string parametro)
    {
        var mediador = ConCentros();
        var cut = RenderizarEn(mediador, UrlConLosTres());

        await cut.Find($"button[aria-label='{nombreDelBoton}']").ClickAsync(new MouseEventArgs());

        var esperado = parametro switch
        {
            "tipo=" => ((TipoIncidencia?)null, (GravedadIncidencia?)GravedadIncidencia.Grave, (Guid?)CentroNorte),
            "gravedad=" => ((TipoIncidencia?)TipoIncidencia.Accidente, (GravedadIncidencia?)null, (Guid?)CentroNorte),
            _ => ((TipoIncidencia?)TipoIncidencia.Accidente, (GravedadIncidencia?)GravedadIncidencia.Grave, (Guid?)null),
        };
        Filtros(mediador.Consultas.Last()).Should().Be(esperado);
        Url().Should().NotContain(parametro);
    }

    [Fact]
    public async Task Guardar_un_filtro_se_lleva_los_tres()
    {
        var mediador = ConCentros();
        var cut = RenderizarEn(mediador, UrlConLosTres());

        await Pastilla(cut, "Filtros guardados").ClickAsync(new MouseEventArgs());
        await cut.FindAll(".barra-filtros-pastillas [role=menuitem]")
            .Single(i => i.TextContent.Trim() == "Guardar filtro").ClickAsync(new MouseEventArgs());
        await cut.Find("[role=dialog] input").InputAsync(new ChangeEventArgs { Value = "Graves del norte" });
        await cut.FindAll("[role=dialog] .modal-pie button").Single(b => b.TextContent.Trim() == "Guardar").ClickAsync(new MouseEventArgs());

        var guardado = mediador.Peticiones.OfType<GuardarFiltroCommand>().Should().ContainSingle().Subject;
        guardado.ValoresJson.Should().Contain("\"tipo\":\"Accidente\"").And.Contain("\"gravedad\":\"Grave\"")
            .And.Contain($"\"centro\":\"{CentroNorte}\"");
    }

    [Fact]
    public async Task Aplicar_un_filtro_guardado_pone_los_tres()
    {
        var mediador = ConCentros();
        mediador.FiltrosGuardados.Add(new FiltroGuardadoDto(Guid.NewGuid(), "Graves del norte", JsonConLosTres(), DateTime.UtcNow));
        var cut = RenderizarEn(mediador, "incidencias");

        await Pastilla(cut, "Filtros guardados").ClickAsync(new MouseEventArgs());
        await cut.FindAll(".barra-filtros-pastillas [role=menuitem]")
            .Single(i => i.TextContent.Trim() == "Graves del norte").ClickAsync(new MouseEventArgs());

        cut.WaitForAssertion(() => Filtros(mediador.Consultas.Last()).Should().Be(LosTres));
        Url().Should().Contain("tipo=Accidente").And.Contain("gravedad=Grave").And.Contain($"centro={CentroNorte}");
    }

    [Fact]
    public void La_vista_recordada_restaura_los_tres()
    {
        var mediador = ConCentros();
        mediador.VistaRecordada = JsonConLosTres();

        var cut = RenderizarEn(mediador, "incidencias");

        cut.WaitForAssertion(() => Filtros(mediador.Consultas.Last()).Should().Be(LosTres));
        Url().Should().Contain("tipo=Accidente").And.Contain("gravedad=Grave").And.Contain($"centro={CentroNorte}");
    }

    [Fact]
    public async Task La_vista_recordada_se_guarda_con_los_tres()
    {
        var mediador = ConCentros();
        var reloj = new VistaRecordadaDeListadoTests.RelojManual();
        Services.AddSingleton<TimeProvider>(reloj);
        var cut = RenderizarEn(mediador, "incidencias");

        await ElegirEnLaPastilla(cut, "Tipo", "Accidente");
        await ElegirEnLaPastilla(cut, "Gravedad", "Grave");
        await ElegirEnLaPastilla(cut, "Centro", "Nave Norte (Cliente Uno — Empresa Uno)");

        // Escribir la vista no repinta nada: WaitForAssertion, que solo repite al repintar, no llegaría a verla.
        reloj.Avanzar(VistaRecordadaDeListado.Rebote);
        await cut.InvokeAsync(() => { });

        mediador.Peticiones.OfType<GuardarVistaRecordadaCommand>().Should().ContainSingle("una escritura por ráfaga")
            .Which.ValoresJson.Should().Contain("\"tipo\":\"Accidente\"").And.Contain("\"gravedad\":\"Grave\"")
            .And.Contain($"\"centro\":\"{CentroNorte}\"");
    }

    [Fact]
    public async Task Si_los_Centros_fallan_sin_llegar_a_ceder_la_siguiente_carga_los_vuelve_a_pedir()
    {
        var mediador = ConCentros();
        mediador.FallosSincronosDeCentros = 1;
        var cut = RenderizarEn(mediador, "incidencias");
        mediador.Consultas.Should().NotBeEmpty("la lista carga igual sin los Centros");

        await ElegirEnLaPastilla(cut, "Tipo", "Accidente");

        mediador.Peticiones.OfType<ObtenerCentrosParaSelectorQuery>().Should().HaveCount(2);
        await ElegirEnLaPastilla(cut, "Centro", "Nave Sur (Cliente Uno — Empresa Uno)");
        mediador.Consultas.Last().CentroId.Should().Be(CentroSur);
    }

    [Fact]
    public void Un_valor_de_URL_que_no_existe_no_filtra()
    {
        var mediador = ConCentros();
        var cut = RenderizarEn(mediador, "incidencias?tipo=Otro&gravedad=7&centro=no-es-un-id");

        var consulta = mediador.Consultas.First();
        (consulta.Tipo, consulta.Gravedad, consulta.CentroId).Should().Be(((TipoIncidencia?)null, (GravedadIncidencia?)null, (Guid?)null));
        cut.Markup.Should().Contain("Todavía no hay incidencias");
    }
}
