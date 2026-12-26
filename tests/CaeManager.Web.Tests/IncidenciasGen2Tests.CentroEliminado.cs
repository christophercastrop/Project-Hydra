using Bunit;
using CaeManager.Application.Common;
using CaeManager.Web.Components.DesignSystem;
using CaeManager.Web.Components.Workspace;
using CaeManager.Web.Features.Incidencias;
using CaeManager.Web.Features.Incidencias.Recursos;
using ClosedXML.Excel;
using FluentAssertions;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Localization;

namespace CaeManager.Web.Tests;

/// <summary>Las Incidencias de un Centro eliminado se siguen viendo, marcadas, en el listado, en el formulario y en el Excel.</summary>
public partial class IncidenciasGen2Tests
{
    private sealed class RegistroExportacionMudo : IRegistroExportacionService
    {
        public Task RegistrarAsync(
            string tipoEntidad, int numeroFilas, IReadOnlyDictionary<string, string> criterios,
            CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    [Fact]
    public void La_fila_de_un_Centro_eliminado_lleva_la_marca_y_no_enlaza_a_su_ficha()
    {
        var mediador = new MediadorControlado
        {
            Filas = [Fila(IdAlfa, "Centro Alfa") with { CentroEliminado = true }, Fila(IdBeta, "Centro Beta")],
        };

        var cut = Renderizar(mediador);
        cut.WaitForAssertion(() => cut.Markup.Should().Contain("Centro Beta"));

        var marcada = cut.FindAll(".incidencia-centro-eliminado").Should().ContainSingle().Subject;
        marcada.TextContent.Should().Contain("Centro Alfa").And.Contain("Centro eliminado");
        cut.FindAll("button.enlace-nombre-fila").Select(b => b.TextContent.Trim()).Should().Equal("Centro Beta");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Enter_abre_la_ficha_del_Centro_salvo_si_esta_eliminado(bool eliminado)
    {
        var mediador = new MediadorControlado { Filas = [Fila(IdAlfa, "Centro Alfa") with { CentroEliminado = eliminado }] };
        var cut = Renderizar(mediador);
        cut.WaitForAssertion(() => cut.Markup.Should().Contain("Centro Alfa"));

        var atajos = cut.FindComponent<AtajosListaTeclado>();
        await cut.InvokeAsync(() => atajos.Instance.RecibirAtajo("j"));
        await cut.InvokeAsync(() => atajos.Instance.RecibirAtajo("Enter"));

        Services.GetRequiredService<ContextWorkspaceService>().EstaAbierto.Should().Be(!eliminado);
    }

    [Fact]
    public async Task El_formulario_de_edicion_dice_que_el_Centro_esta_eliminado()
    {
        var mediador = new MediadorControlado { Filas = [Fila(IdAlfa, "Centro Alfa") with { CentroEliminado = true }] };
        mediador.Detalles[IdAlfa] = Detalle(IdAlfa, "Centro Alfa", VersionAlfa, "Caída en la nave") with { CentroEliminado = true };
        var cut = Renderizar(mediador);
        cut.WaitForAssertion(() => cut.Markup.Should().Contain("Centro Alfa"));

        await cut.Find("table .menu-acciones-disparador").ClickAsync(new());
        await cut.FindAll(".menu-acciones-item").Single(b => b.TextContent.Trim() == "Editar").ClickAsync(new());

        cut.Find(".drawer-panel .texto-vacio-seccion").TextContent.Should().Be("Centro Alfa (Centro eliminado)");
    }

    [Fact]
    public async Task La_exportacion_marca_el_Centro_eliminado()
    {
        var mediador = new MediadorControlado
        {
            Filas = [Fila(IdAlfa, "Centro Alfa") with { CentroEliminado = true }, Fila(IdBeta, "Centro Beta")],
        };

        var resultado = await IncidenciasEndpoints.ExportarAsync(
            mediador, new RegistroExportacionMudo(), Services.GetRequiredService<IStringLocalizer<TextosIncidencias>>(), default);

        using var libro = new XLWorkbook(resultado.Should().BeOfType<FileStreamHttpResult>().Subject.FileStream);
        var hoja = libro.Worksheets.Single();
        hoja.Cell(2, 1).GetString().Should().Be("Centro Alfa (Centro eliminado)");
        hoja.Cell(3, 1).GetString().Should().Be("Centro Beta");
    }
}
