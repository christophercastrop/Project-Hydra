using Bunit;
using CaeManager.Application.Comunicaciones.Commands.ResponderConversacion;
using CaeManager.Application.Comunicaciones.Queries.ObtenerConversacionPorId;
using CaeManager.Application.Comunicaciones.Queries.ObtenerDireccionesDeRespuesta;
using CaeManager.Application.Integraciones;
using CaeManager.Domain.Common;
using CaeManager.Web.Features.Comunicaciones.Components;
using CaeManager.Web.Features.Comunicaciones.Pages;
using FluentAssertions;
using Microsoft.AspNetCore.Components.Forms;
using Microsoft.AspNetCore.Components.Web;

namespace CaeManager.Web.Tests;

/// <summary>El «Para» del editor es la dirección que viaja en el envío, y la que pide el correo solo se usa si se elige y se confirma.</summary>
public partial class ComunicacionesGen2Tests
{
    private const string QuienEscribio = "carmen.ruiz@refrielectric.es";
    private const string LaQuePideElCorreo = "buzon-comun@otra.example";

    private async Task<(IRenderedComponent<Bandeja> Cut, MediadorControlado Mediador)> ResponderAUnCorreoQuePideOtraDireccionAsync(
        bool seLeenLasDirecciones = true, bool sinPermisoParaElegir = false)
    {
        var conversacion = Conversacion("Documentación pendiente", ClienteRefrielectric);
        ConversacionDetalleDto detalle = DetalleDe(conversacion) with { DestinatarioRespuesta = QuienEscribio };
        var escenario = new Escenario
        {
            Detalle = _ => detalle,
            AlResponder = c => !c.OtraDireccionVista ? Result.Fallo(DireccionesDeRespuesta.PideOtraDireccion)
                : sinPermisoParaElegir && c.ResponderA == QuienEscribio
                    ? Result.Fallo(Error.Crear(CodigosErrorMicrosoft365.SinPermisoEscritura, "Este buzón no permite cambiar a quién se responde."))
                    : Result.Exito(),
            Interceptar = p => p is ObtenerDireccionesDeRespuestaQuery
                ? Task.FromResult<object?>(seLeenLasDirecciones
                    ? Result.Exito(new DireccionesDeRespuestaDto(detalle.Version, QuienEscribio, [LaQuePideElCorreo]))
                    : Result.Fallo<DireccionesDeRespuestaDto>(Error.Crear("x", "No se ha podido leer.")))
                : null,
        };
        escenario.Conversaciones.Add(conversacion);
        var (cut, mediador) = Renderizar(escenario);
        await SeleccionarFila(cut, "Documentación pendiente");
        await Escribir(cut, "Recibido, gracias.");
        Para(cut).Should().Be($"Para: {QuienEscribio}");

        await Enviar(cut);
        return (cut, mediador);
    }

    private static string Para(IRenderedComponent<Bandeja> cut) => cut.Find("[data-testid=composer-para]").TextContent;

    private static List<ResponderConversacionCommand> Respuestas(MediadorControlado mediador) =>
        mediador.Enviados.OfType<ResponderConversacionCommand>().ToList();

    private static Task ConfirmarDestino(IRenderedComponent<Bandeja> cut) =>
        cut.Find("[data-testid=confirmar-destino]").ClickAsync(new MouseEventArgs());

    private static Task ElegirDestino(IRenderedComponent<Bandeja> cut, string direccion) =>
        cut.InvokeAsync(() => cut.FindComponent<ComposerBar>().Instance.OnDestinoElegido.InvokeAsync(direccion));

    [Fact]
    public async Task Si_el_correo_pide_otra_direccion_se_avisa_y_por_defecto_sale_a_quien_escribio()
    {
        var (cut, mediador) = await ResponderAUnCorreoQuePideOtraDireccionAsync();

        cut.Find("[data-testid=aviso-otra-direccion]").TextContent.Should().Contain(LaQuePideElCorreo);
        cut.FindComponent<ComposerBar>().Instance.Texto.Should().Be("Recibido, gracias.", "lo escrito no se pierde");
        cut.FindAll(".composer-correo button").Single(b => b.TextContent.Trim() == "Enviar").HasAttribute("disabled").Should().BeTrue();
        await cut.Find(".composer-correo").KeyDownAsync(new KeyboardEventArgs { Key = "Enter", CtrlKey = true });
        Respuestas(mediador).Should().ContainSingle("falta confirmar a quién va")
            .Which.ResponderA.Should().Be(QuienEscribio);

        await ConfirmarDestino(cut);
        await Enviar(cut);

        Respuestas(mediador).Should().HaveCount(2);
        Respuestas(mediador)[1].Should().Match<ResponderConversacionCommand>(c => c.ResponderA == QuienEscribio && c.OtraDireccionVista);
    }

    [Fact]
    public async Task La_otra_direccion_solo_se_usa_si_se_elige_y_es_la_que_se_anuncia()
    {
        var (cut, mediador) = await ResponderAUnCorreoQuePideOtraDireccionAsync();

        await ElegirDestino(cut, LaQuePideElCorreo);
        await ConfirmarDestino(cut);
        Para(cut).Should().Be($"Para: {LaQuePideElCorreo}");
        await Enviar(cut);

        Respuestas(mediador)[1].ResponderA.Should().Be(LaQuePideElCorreo);
    }

    /// <summary>El buzón no puede fijar el destinatario: a la dirección que pide el correo sí responde, así que se puede cambiar la elección.</summary>
    [Fact]
    public async Task Si_el_buzon_no_puede_responder_a_quien_escribio_se_puede_elegir_la_otra()
    {
        var (cut, mediador) = await ResponderAUnCorreoQuePideOtraDireccionAsync(sinPermisoParaElegir: true);
        await ConfirmarDestino(cut);
        await Enviar(cut);

        cut.FindAll("[data-testid=confirmar-destino]").Should().ContainSingle();
        cut.FindComponent<ComposerBar>().Instance.Texto.Should().Be("Recibido, gracias.", "lo escrito no se pierde");
        await ElegirDestino(cut, LaQuePideElCorreo);
        await ConfirmarDestino(cut);
        await Enviar(cut);

        Respuestas(mediador).Select(r => r.ResponderA).Should().Equal(QuienEscribio, QuienEscribio, LaQuePideElCorreo);
    }

    [Fact]
    public async Task Una_direccion_que_no_se_ha_ofrecido_no_se_puede_elegir()
    {
        var (cut, _) = await ResponderAUnCorreoQuePideOtraDireccionAsync();

        await ElegirDestino(cut, "ajena@tercero.example");

        Para(cut).Should().Be($"Para: {QuienEscribio}");
    }

    [Theory]
    [InlineData(LaQuePideElCorreo, true)]
    [InlineData(QuienEscribio, false)]
    public async Task Un_archivo_anadido_despues_obliga_a_confirmar_otra_vez_la_otra_direccion(string elegida, bool vuelveAPreguntar)
    {
        var (cut, _) = await ResponderAUnCorreoQuePideOtraDireccionAsync();
        await ElegirDestino(cut, elegida);
        await ConfirmarDestino(cut);

        var archivo = new ArchivoRetenido("tc2.pdf", [1, 2, 3], Task.CompletedTask);
        await cut.InvokeAsync(() => cut.FindComponent<ComposerBar>().Instance.OnArchivosSeleccionados.InvokeAsync(new InputFileChangeEventArgs([archivo])));

        cut.FindAll("[data-testid=confirmar-destino]").Should().HaveCount(vuelveAPreguntar ? 1 : 0);
        Para(cut).Should().Be($"Para: {elegida}");
    }

    [Fact]
    public async Task Si_no_se_puede_leer_la_otra_direccion_se_puede_responder_a_quien_escribio()
    {
        var (cut, mediador) = await ResponderAUnCorreoQuePideOtraDireccionAsync(seLeenLasDirecciones: false);

        cut.Find("[data-testid=aviso-otra-direccion]").TextContent.Should().Contain("no se ha podido leer");
        await ConfirmarDestino(cut);
        await Enviar(cut);

        Respuestas(mediador)[1].ResponderA.Should().Be(QuienEscribio);
    }
}
