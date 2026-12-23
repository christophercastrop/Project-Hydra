using Bunit;
using CaeManager.Domain.Comunicaciones;
using CaeManager.Web.Features.Comunicaciones.Components;
using FluentAssertions;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;

namespace CaeManager.Web.Tests;

/// <summary>
/// El editor de correo con una revisión por confirmar, sin la página: ella tampoco deja enviar, y taparía que el editor dejara de
/// bloquearlo.
/// </summary>
public class ComposerBarRevisionTests : BunitContext
{
    private int _envios;

    public ComposerBarRevisionTests()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        Services.AddLocalization();
    }

    private IRenderedComponent<ComposerBar> Pintar(bool pendiente, bool novedades = true) => Render<ComposerBar>(p => p
        .Add(c => c.Canal, CanalConversacion.Correo)
        .Add(c => c.Texto, "Recibido, gracias.")
        .Add(c => c.RevisionPendiente, pendiente)
        .Add(c => c.NovedadesCargadas, novedades)
        .Add(c => c.OnEnviar, () => _envios++));

    private static KeyboardEventArgs CtrlIntro(bool repetida = false) => new() { Key = "Enter", CtrlKey = true, Repeat = repetida };

    [Theory]
    [InlineData(true, 0)]
    [InlineData(false, 1)]
    public async Task El_atajo_solo_envia_sin_revision_pendiente(bool pendiente, int envios)
    {
        var cut = Pintar(pendiente);

        await cut.Find(".composer-correo").KeyDownAsync(CtrlIntro());

        _envios.Should().Be(envios);
    }

    [Fact]
    public async Task Una_tecla_mantenida_no_envia()
    {
        var cut = Pintar(pendiente: false);

        await cut.Find(".composer-correo").KeyDownAsync(CtrlIntro(repetida: true));

        _envios.Should().Be(0);
    }

    [Theory]
    [InlineData(true, "confirmar-revision")]
    [InlineData(false, "volver-a-cargar")]
    public void El_aviso_ofrece_un_solo_paso_y_queda_fuera_de_lo_que_escucha_el_atajo(bool novedades, string boton)
    {
        var cut = Pintar(pendiente: true, novedades);

        cut.FindAll("[role=status] [data-testid]").Select(b => b.GetAttribute("data-testid")).Should().Equal(boton);
        cut.FindAll(".composer-correo [role=status]").Should().BeEmpty();
    }

    [Fact]
    public async Task Al_confirmar_el_foco_vuelve_al_texto()
    {
        IRenderedComponent<ComposerBar> cut = null!;
        cut = Render<ComposerBar>(p => p
            .Add(c => c.Canal, CanalConversacion.Correo)
            .Add(c => c.Texto, "Recibido, gracias.")
            .Add(c => c.RevisionPendiente, true)
            .Add(c => c.NovedadesCargadas, true)
            .Add(c => c.OnRevisionConfirmada, () => cut.Render(q => q.Add(c => c.RevisionPendiente, false))));

        await cut.Find("[data-testid=confirmar-revision]").ClickAsync(new MouseEventArgs());

        JSInterop.VerifyFocusAsyncInvoke(calledTimes: 1);
        cut.FindAll("[data-testid=confirmar-revision]").Should().BeEmpty();
    }
}
