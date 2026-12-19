using Bunit;
using CaeManager.Application.Comunicaciones;
using CaeManager.Application.Comunicaciones.Commands.AprobarRecordatorioConversacion;
using CaeManager.Application.Comunicaciones.Commands.MigrarConversacionACorreo;
using CaeManager.Application.Comunicaciones.Commands.ResponderConversacion;
using CaeManager.Application.Comunicaciones.Commands.ResponderConversacionWhatsApp;
using CaeManager.Application.Comunicaciones.Queries.ObtenerConversacionPorId;
using CaeManager.Application.Comunicaciones.Queries.ObtenerRecordatorioPropuestoConversacion;
using CaeManager.Domain.Common;
using CaeManager.Domain.Comunicaciones;
using CaeManager.Web.Features.Comunicaciones.Components;
using CaeManager.Web.Features.Comunicaciones.Pages;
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

    /// <summary>Releer el hilo vuelve a montar el recordatorio: el texto editado tiene que seguir ahí, y el segundo intento ya cuenta la respuesta vista.</summary>
    [Fact]
    public async Task Si_otra_persona_contesto_antes_el_recordatorio_editado_no_se_pierde_al_releer_el_hilo()
    {
        var conversacion = Conversacion("Documentación pendiente", ClienteRefrielectric);
        var detalle = DetalleDe(conversacion);
        var escenario = new Escenario { Detalle = _ => detalle };
        escenario.Conversaciones.Add(conversacion);
        var propuesta = new RecordatorioPropuestoDto(Guid.NewGuid(), DateTime.UtcNow.AddDays(-3), DateTime.UtcNow.AddHours(-1), "cae@mnorte.example");
        var relectura = Retenida();
        var lecturas = 0;
        escenario.Interceptar = p => p switch
        {
            ObtenerConversacionPorIdQuery when ++lecturas > 1 => relectura.Task,
            ObtenerRecordatorioPropuestoConversacionQuery => Ya(propuesta),
            AprobarRecordatorioConversacionCommand => Ya(Result.Fallo(Error.Crear(RespuestasSinVer.Codigo, "Ya ha salido otra respuesta."))),
            _ => null
        };
        var (cut, mediador) = Renderizar(escenario);
        await SeleccionarFila(cut, "Documentación pendiente");
        cut.WaitForAssertion(() => cut.FindAll(".recordatorio-propuesto").Should().ContainSingle());
        await Revisar(cut);
        await cut.FindComponent<RecordatorioPropuesto>().Find("textarea").InputAsync(new ChangeEventArgs { Value = "Mi texto editado" });

        detalle = detalle with
        {
            Mensajes = [.. detalle.Mensajes, new MensajeDetalleDto(Guid.NewGuid(), DireccionMensaje.Saliente, CanalConversacion.Correo,
                "equipo@ejemplo.test", "<p>La que ya salió.</p>", conversacion.FechaUltimoMensajeUtc, [], null, [])]
        };
        var primerIntento = Aprobar(cut);
        cut.WaitForAssertion(() => cut.FindAll(".recordatorio-propuesto").Should().BeEmpty("releer el hilo desmonta la fila"));
        relectura.SetResult(detalle);
        await primerIntento;
        cut.WaitForAssertion(() => cut.FindAll(".recordatorio-propuesto").Should().ContainSingle("sigue propuesto"));
        cut.Markup.Should().Contain("La que ya salió.");
        await Revisar(cut);
        await Aprobar(cut);

        mediador.Enviados.OfType<AprobarRecordatorioConversacionCommand>().Select(c => (c.CuerpoHtml, c.SalientesVistos))
            .Should().Equal(("Mi texto editado", 0), ("Mi texto editado", 1));

        static Task Pulsar(IRenderedComponent<Bandeja> cut, string selector, string texto) =>
            cut.FindComponent<RecordatorioPropuesto>().FindAll(selector).Single(b => b.TextContent.Trim() == texto).ClickAsync(new MouseEventArgs());
        static Task Revisar(IRenderedComponent<Bandeja> cut) => Pulsar(cut, "button", "Revisar");
        static Task Aprobar(IRenderedComponent<Bandeja> cut) => Pulsar(cut, ".drawer-pie button", "Aprobar y enviar");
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