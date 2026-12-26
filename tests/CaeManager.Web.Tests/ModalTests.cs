using Bunit;
using CaeManager.Web.Components.DesignSystem;
using FluentAssertions;
using Microsoft.AspNetCore.Components.Web;
using Xunit;

namespace CaeManager.Web.Tests;

/// <summary>
/// Cubre el cierre con Escape (hallazgo P0-8 de Project-Hydra-Negocio/MATURITY_REVIEW.md
/// — Project-Hydra-Negocio/tecnico/docs/archive/design/DESIGN_SYSTEM.md prometía "Escape para cerrar overlays" y Modal no lo
/// implementaba). El focus trap en sí vive en dialogo-foco.js y no es
/// testable aquí sin navegador real — ver el comentario de mejor esfuerzo en
/// Modal.razor.ActivarTrampaFocoAsync.
/// </summary>
public class ModalTests : BunitContext
{
    [Fact]
    public async Task Escape_cierra_el_modal_cuando_CerrarAlHacerClicFuera_es_true()
    {
        bool? valorNotificado = null;
        var cut = Render<Modal>(parametros => parametros
            .Add(p => p.Visible, true)
            .Add(p => p.VisibleChanged, v => valorNotificado = v)
            .Add(p => p.Titulo, "Prueba")
            .AddChildContent("<p>Contenido</p>"));

        await cut.Find(".modal-contenido").KeyDownAsync(new KeyboardEventArgs { Key = "Escape" });

        valorNotificado.Should().BeFalse();
    }

    [Fact]
    public async Task Escape_no_cierra_el_modal_con_trabajo_sin_guardar()
    {
        bool? valorNotificado = null;
        var cut = Render<Modal>(parametros => parametros
            .Add(p => p.Visible, true)
            .Add(p => p.VisibleChanged, v => valorNotificado = v)
            .Add(p => p.Titulo, "Prueba")
            .Add(p => p.CerrarAlHacerClicFuera, false)
            .AddChildContent("<p>Contenido</p>"));

        await cut.Find(".modal-contenido").KeyDownAsync(new KeyboardEventArgs { Key = "Escape" });

        valorNotificado.Should().BeNull();
    }

    [Fact]
    public async Task Otras_teclas_no_cierran_el_modal()
    {
        bool? valorNotificado = null;
        var cut = Render<Modal>(parametros => parametros
            .Add(p => p.Visible, true)
            .Add(p => p.VisibleChanged, v => valorNotificado = v)
            .Add(p => p.Titulo, "Prueba")
            .AddChildContent("<p>Contenido</p>"));

        await cut.Find(".modal-contenido").KeyDownAsync(new KeyboardEventArgs { Key = "Enter" });

        valorNotificado.Should().BeNull();
    }

    [Fact]
    public void Bloqueante_no_pinta_el_boton_cerrar()
    {
        var cut = Render<Modal>(parametros => parametros
            .Add(p => p.Visible, true)
            .Add(p => p.Titulo, "Prueba")
            .Add(p => p.Bloqueante, true)
            .AddChildContent("<p>Contenido</p>"));

        cut.FindAll(".modal-cerrar").Should().BeEmpty();
    }

    [Fact]
    public async Task Bloqueante_no_cierra_con_Escape_aunque_CerrarAlHacerClicFuera_sea_true()
    {
        bool? valorNotificado = null;
        var cut = Render<Modal>(parametros => parametros
            .Add(p => p.Visible, true)
            .Add(p => p.VisibleChanged, v => valorNotificado = v)
            .Add(p => p.Titulo, "Prueba")
            .Add(p => p.Bloqueante, true)
            .AddChildContent("<p>Contenido</p>"));

        await cut.Find(".modal-contenido").KeyDownAsync(new KeyboardEventArgs { Key = "Escape" });

        valorNotificado.Should().BeNull();
    }

    [Fact]
    public async Task Bloqueante_no_cierra_al_clicar_fuera()
    {
        bool? valorNotificado = null;
        var cut = Render<Modal>(parametros => parametros
            .Add(p => p.Visible, true)
            .Add(p => p.VisibleChanged, v => valorNotificado = v)
            .Add(p => p.Titulo, "Prueba")
            .Add(p => p.Bloqueante, true)
            .AddChildContent("<p>Contenido</p>"));

        await cut.Find(".modal-superposicion").ClickAsync();

        valorNotificado.Should().BeNull();
    }

    [Fact]
    public void Sin_Bloqueante_sigue_pintando_el_boton_cerrar()
    {
        var cut = Render<Modal>(parametros => parametros
            .Add(p => p.Visible, true)
            .Add(p => p.Titulo, "Prueba")
            .AddChildContent("<p>Contenido</p>"));

        cut.FindAll(".modal-cerrar").Should().ContainSingle();
    }
}
