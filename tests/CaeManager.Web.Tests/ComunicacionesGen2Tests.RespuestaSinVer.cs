using CaeManager.Application.Comunicaciones;
using CaeManager.Application.Comunicaciones.Commands.ResponderConversacion;
using CaeManager.Application.Comunicaciones.Queries.ObtenerConversacionPorId;
using CaeManager.Domain.Common;
using CaeManager.Domain.Comunicaciones;
using FluentAssertions;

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
}