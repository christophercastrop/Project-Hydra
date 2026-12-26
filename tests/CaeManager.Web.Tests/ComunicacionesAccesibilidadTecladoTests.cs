using Bunit;
using CaeManager.Application.Comunicaciones.Queries.ObtenerConversaciones;
using CaeManager.Application.Comunicaciones.Queries.ObtenerMensajesBuzonPersonal;
using CaeManager.Domain.Comunicaciones;
using CaeManager.Infrastructure.Identity;
using CaeManager.Web.Features.Comunicaciones.Components;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;

namespace CaeManager.Web.Tests;

/// <summary>
/// Las filas de la lista de Comunicaciones se abren con teclado: el identificativo de cada una es un botón nativo (Tab + Enter/Espacio).
/// El botón no lleva manejador propio; su clic sube a la fila, así que cada pulsación abre una sola vez.
/// bUnit no observa el foco ni las teclas: fija el elemento nativo, su nombre y el reparto del clic.
/// </summary>
public class ComunicacionesAccesibilidadTecladoTests : BunitContext
{
    public ComunicacionesAccesibilidadTecladoTests()
    {
        Services.AddLogging().AddLocalization();
        AddAuthorization().SetAuthorized("persona").SetRoles(Roles.GestorCae);
    }

    [Fact]
    public void La_fila_de_conversacion_tiene_un_boton_con_remitente_y_asunto_por_nombre()
    {
        var fila = Render<FilaConversacion>(p => p.Add(c => c.Conversacion, Conversacion()));

        var boton = fila.FindAll("button").Should().ContainSingle().Subject;
        boton.GetAttribute("type").Should().Be("button");
        Referidos(fila, boton, "aria-labelledby").Should().Be("contacto@ejemplo.test Certificado pendiente");
        Referidos(fila, boton, "aria-describedby").Should().NotBeEmpty("la fecha sigue anunciándose");
        boton.QuerySelectorAll("div, button").Should().BeEmpty("un botón solo admite contenido de frase y no anida otro");
    }

    [Theory]
    [InlineData("button.fila-abrir")]
    [InlineData(".bandeja-fila-avatar")]
    public async Task Pulsar_el_boton_o_el_resto_de_la_fila_de_conversacion_la_abre_una_sola_vez(string donde)
    {
        var conversacion = Conversacion();
        var abiertas = new List<Guid>();
        var fila = Render<FilaConversacion>(p => p
            .Add(c => c.Conversacion, conversacion)
            .Add(c => c.OnSeleccionar, id => abiertas.Add(id)));

        await fila.Find(donde).ClickAsync();

        abiertas.Should().Equal(conversacion.Id);
    }

    [Fact]
    public async Task Revisar_propuesta_queda_fuera_del_boton_de_la_fila_y_tambien_abre_una_sola_vez()
    {
        var conversacion = Conversacion() with { RecordatorioPropuesto = true };
        var abiertas = new List<Guid>();
        var fila = Render<FilaConversacion>(p => p
            .Add(c => c.Conversacion, conversacion)
            .Add(c => c.OnSeleccionar, id => abiertas.Add(id)));

        fila.FindAll(".fila-abrir [data-testid=revisar-propuesta]").Should().BeEmpty();
        await fila.Find("[data-testid=revisar-propuesta]").ClickAsync();

        abiertas.Should().Equal(conversacion.Id);
    }

    [Theory]
    [InlineData(true, "true")]
    [InlineData(false, null)]
    public void La_fila_de_conversacion_abierta_lo_dice_en_su_boton(bool activa, string? esperado)
    {
        var fila = Render<FilaConversacion>(p => p.Add(c => c.Conversacion, Conversacion()).Add(c => c.Activa, activa));

        fila.Find("button.fila-abrir").GetAttribute("aria-current").Should().Be(esperado);
    }

    [Fact]
    public void La_fila_del_buzon_personal_tiene_un_boton_con_remitente_y_asunto_por_nombre()
    {
        var fila = Render<FilaMensajeBuzonPersonal>(p => p.Add(c => c.Mensaje, Mensaje()));

        var boton = fila.FindAll("button").Should().ContainSingle().Subject;
        boton.GetAttribute("type").Should().Be("button");
        boton.Children.Where(h => h.GetAttribute("aria-hidden") != "true").Select(h => h.TextContent.Trim())
            .Should().Equal("contacto@ejemplo.test", "Certificado pendiente");
        boton.QuerySelectorAll("div, button").Should().BeEmpty();
    }

    [Theory]
    [InlineData("button.fila-abrir")]
    [InlineData(".bandeja-fila-avatar")]
    public async Task Pulsar_el_boton_o_el_resto_de_la_fila_del_buzon_personal_la_abre_una_sola_vez(string donde)
    {
        var mensaje = Mensaje();
        var abiertas = new List<Guid>();
        var fila = Render<FilaMensajeBuzonPersonal>(p => p
            .Add(c => c.Mensaje, mensaje)
            .Add(c => c.OnSeleccionar, id => abiertas.Add(id)));

        await fila.Find(donde).ClickAsync();

        abiertas.Should().Equal(mensaje.ConversacionId);
    }

    [Theory]
    [InlineData(true, "true")]
    [InlineData(false, null)]
    public void La_fila_abierta_del_buzon_personal_lo_dice_en_su_boton(bool activa, string? esperado)
    {
        var fila = Render<FilaMensajeBuzonPersonal>(p => p.Add(c => c.Mensaje, Mensaje()).Add(c => c.Activa, activa));

        fila.Find("button.fila-abrir").GetAttribute("aria-current").Should().Be(esperado);
    }

    private static string Referidos(IRenderedComponent<FilaConversacion> fila, AngleSharp.Dom.IElement boton, string atributo) =>
        string.Join(' ', boton.GetAttribute(atributo)!.Split(' ').Select(id => fila.Find($"#{id}").TextContent.Trim()));

    private static ConversacionListaDto Conversacion() => new(
        Guid.NewGuid(), null, null, "Certificado pendiente", EstadoConversacion.Abierta, null, "contacto@ejemplo.test", "Texto",
        DateTime.UtcNow, 1, CanalConversacion.Correo, null, DireccionMensaje.Entrante);

    private static MensajeBuzonPersonalDto Mensaje() => new(
        Guid.NewGuid(), Guid.NewGuid(), "Certificado pendiente", "contacto@ejemplo.test", "<p>Texto</p>", DateTime.UtcNow,
        false, null, MotivoRuidoMensaje.Ninguno);
}
