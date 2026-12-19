using Bunit;
using CaeManager.Application.Comunicaciones;
using CaeManager.Application.Comunicaciones.Commands.MigrarConversacionACorreo;
using CaeManager.Application.Comunicaciones.Commands.ResponderConversacion;
using CaeManager.Application.Comunicaciones.Commands.ResponderConversacionWhatsApp;
using CaeManager.Application.Comunicaciones.Queries.ObtenerConversacionPorId;
using CaeManager.Domain.Common;
using CaeManager.Domain.Comunicaciones;
using FluentAssertions;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;

namespace CaeManager.Web.Tests;

public partial class ComunicacionesGen2Tests
{
    /// <summary>Otra persona contesta mientras se escribe: no sale nada, se enseña su respuesta y lo escrito sigue listo para enviar.</summary>
    [Fact]
    public async Task Si_otra_persona_contesto_antes_se_ensena_su_respuesta_y_se_conserva_lo_escrito()
    {
        var conversacion = Conversacion("Documentación pendiente", ClienteRefrielectric);
        var detalle = DetalleDe(conversacion);
        var escenario = new Escenario { Detalle = _ => detalle };
        escenario.Conversaciones.Add(conversacion);
        escenario.AlResponder = orden => orden.SalientesVistos < detalle.Mensajes.Count(m => m.Direccion == DireccionMensaje.Saliente)
            ? Result.Fallo(Error.Crear(RespuestasSinVer.Codigo, "Ya ha salido otra respuesta."))
            : Result.Exito();
        var (cut, mediador) = Renderizar(escenario);
        await SeleccionarFila(cut, "Documentación pendiente");
        await Escribir(cut, "Recibido, gracias.");

        detalle = detalle with
        {
            Mensajes = [.. detalle.Mensajes, new MensajeDetalleDto(Guid.NewGuid(), DireccionMensaje.Saliente, CanalConversacion.Correo,
                "equipo@ejemplo.test", "<p>La que ya salió.</p>", conversacion.FechaUltimoMensajeUtc, [], null, [])]
        };
        await Enviar(cut);

        cut.Markup.Should().Contain("La que ya salió.");
        await Enviar(cut);

        mediador.Enviados.OfType<ResponderConversacionCommand>().Select(c => (c.CuerpoHtml, c.SalientesVistos))
            .Should().Equal(("Recibido, gracias.", 0), ("Recibido, gracias.", 1));
    }

    /// <summary>Los otros dos envíos también dicen cuántas respuestas enseñaba el hilo; el acuse automático no cuenta.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WhatsApp_y_la_continuacion_por_correo_dicen_las_respuestas_vistas(bool ventanaCerrada)
    {
        var conversacion = Conversacion("Aviso por WhatsApp", ClienteRefrielectric) with { Canal = CanalConversacion.WhatsApp };
        var entrante = DateTime.UtcNow.AddHours(ventanaCerrada ? -30 : -1);
        MensajeDetalleDto Saliente(bool automatico) => new(Guid.NewGuid(), DireccionMensaje.Saliente, CanalConversacion.WhatsApp,
            "equipo@ejemplo.test", "Texto", entrante, [], null, [], EsAutomatico: automatico);
        var original = DetalleDe(conversacion);
        var detalle = original with
        {
            Canal = CanalConversacion.WhatsApp,
            FechaUltimoMensajeEntranteUtc = entrante,
            Mensajes = [.. original.Mensajes, Saliente(automatico: false), Saliente(automatico: true)]
        };
        var escenario = new Escenario { Detalle = _ => detalle };
        escenario.Conversaciones.Add(conversacion);
        escenario.Interceptar = p => p is ResponderConversacionWhatsAppCommand or MigrarConversacionACorreoCommand
            ? Task.FromResult<object?>(Result.Exito()) : null;
        var (cut, mediador) = Renderizar(escenario);
        await SeleccionarFila(cut, "Aviso por WhatsApp");

        if (ventanaCerrada)
        {
            await cut.Find(".composer-fallback input").InputAsync(new ChangeEventArgs { Value = "persona@ejemplo.test" });
            await cut.Find(".composer-fallback textarea").InputAsync(new ChangeEventArgs { Value = "Seguimos por aquí." });
            await Boton(cut, ".composer-acciones button", "Continuar por correo").ClickAsync(new MouseEventArgs());
            mediador.Enviados.OfType<MigrarConversacionACorreoCommand>().Should().ContainSingle().Which.SalientesVistos.Should().Be(1);
        }
        else
        {
            await cut.Find(".composer-whatsapp-input").InputAsync(new ChangeEventArgs { Value = "Recibido." });
            await cut.Find(".composer-boton-enviar-circular").ClickAsync(new MouseEventArgs());
            mediador.Enviados.OfType<ResponderConversacionWhatsAppCommand>().Should().ContainSingle().Which.SalientesVistos.Should().Be(1);
        }
    }
}