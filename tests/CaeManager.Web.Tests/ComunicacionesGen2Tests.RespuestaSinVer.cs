using Bunit;
using CaeManager.Application.Comunicaciones;
using CaeManager.Application.Comunicaciones.Commands.AprobarRecordatorioConversacion;
using CaeManager.Application.Comunicaciones.Commands.CrearNotaInternaConversacion;
using CaeManager.Application.Comunicaciones.Commands.MigrarConversacionACorreo;
using CaeManager.Application.Comunicaciones.Commands.ResponderConversacion;
using CaeManager.Application.Comunicaciones.Commands.ResponderConversacionWhatsApp;
using CaeManager.Application.Comunicaciones.Queries.ObtenerMacros;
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
        var aprobado = false;
        escenario.Interceptar = p => p switch
        {
            ObtenerConversacionPorIdQuery when ++lecturas == 2 => relectura.Task,
            ObtenerRecordatorioPropuestoConversacionQuery => Ya(aprobado ? null : propuesta),
            // Como el servidor: con menos respuestas vistas de las que hay, no sale; con todas vistas, sale.
            AprobarRecordatorioConversacionCommand orden => orden.SalientesVistos < SalientesHumanas(detalle)
                ? Ya(Result.Fallo(Error.Crear(RespuestasSinVer.Codigo, "Ya ha salido otra respuesta.")))
                : Ya(RegistrarAprobacion()),
            _ => null
        };

        Result RegistrarAprobacion()
        {
            aprobado = true;
            return Result.Exito();
        }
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
        cut.WaitForAssertion(() => cut.FindAll(".recordatorio-propuesto").Should().BeEmpty("el segundo intento, ya vista la respuesta, sale"));

        static Task Pulsar(IRenderedComponent<Bandeja> cut, string selector, string texto) =>
            cut.FindComponent<RecordatorioPropuesto>().FindAll(selector).Single(b => b.TextContent.Trim() == texto).ClickAsync(new MouseEventArgs());
        static Task Revisar(IRenderedComponent<Bandeja> cut) => Pulsar(cut, "button", "Revisar");
        static Task Aprobar(IRenderedComponent<Bandeja> cut) => Pulsar(cut, ".drawer-pie button", "Aprobar y enviar");
    }

    /// <summary>Al no salir una respuesta, el hilo se relee en sitio: ni la nota interna a medias ni el redactor se desmontan.</summary>
    [Fact]
    public async Task Si_otra_persona_contesto_antes_la_nota_interna_a_medias_no_se_pierde_al_releer_el_hilo()
    {
        var conversacion = Conversacion("Documentación pendiente", ClienteRefrielectric);
        var detalle = DetalleDe(conversacion);
        var escenario = new Escenario { Detalle = _ => detalle };
        escenario.Conversaciones.Add(conversacion);
        escenario.AlResponder = _ => Result.Fallo(Error.Crear(RespuestasSinVer.Codigo, "Ya ha salido otra respuesta."));
        var relectura = Retenida();
        var lecturas = 0;
        escenario.Interceptar = p => p is ObtenerConversacionPorIdQuery && ++lecturas > 1 ? relectura.Task : null;
        var (cut, _) = Renderizar(escenario);
        await SeleccionarFila(cut, "Documentación pendiente");
        await cut.Find(".composer-nota-interna textarea").InputAsync(new ChangeEventArgs { Value = "Llamar antes de contestar." });
        var ediciones = cut.FindComponent<RepartoAdjuntosPanel>().Instance.Ediciones;
        await Escribir(cut, "Recibido, gracias.");

        var nota = cut.FindComponent<ComposerNotaInterna>().Instance;
        var envio = Enviar(cut);
        cut.WaitForAssertion(() => lecturas.Should().Be(2, "no salió: se relee el hilo"));
        cut.FindComponent<ComposerNotaInterna>().Instance.Should().BeSameAs(nota, "se relee en sitio, sin el esqueleto que desmonta el redactor");
        relectura.SetResult(detalle);
        await envio;

        cut.WaitForAssertion(() => cut.FindComponent<ComposerNotaInterna>().Instance.Borrador.Texto.Should().Be("Llamar antes de contestar."));
        cut.FindComponent<ComposerNotaInterna>().Instance.Should().BeSameAs(nota);
        cut.FindComponent<RepartoAdjuntosPanel>().Instance.Ediciones.Should().BeSameAs(ediciones, "las fechas a medias del reparto tampoco se pierden");
    }

    /// <summary>La nota de A se guarda tarde, con B ya abierta y otra nota empezada: se vacía la de A, no la de B.</summary>
    [Fact]
    public async Task Una_nota_interna_que_termina_de_guardarse_tarde_no_vacia_la_de_otra_conversacion()
    {
        var (escenario, _, _) = DosConversacionesDeLaMismaAgenda();
        var guardado = Retenida();
        escenario.Interceptar = p => p is CrearNotaInternaConversacionCommand ? guardado.Task : null;
        var (cut, _) = Renderizar(escenario);
        await SeleccionarFila(cut, "Documentación pendiente");
        await cut.Find(".composer-nota-interna textarea").InputAsync(new ChangeEventArgs { Value = "Nota de A." });
        var guardar = cut.Find(".composer-nota-interna button").ClickAsync(new MouseEventArgs());

        var borradorDeA = cut.FindComponent<ComposerNotaInterna>().Instance.Borrador;
        var edicionesDeA = cut.FindComponent<RepartoAdjuntosPanel>().Instance.Ediciones;
        // Vacía un momento para cambiar de conversación sin la confirmación de abandono, que aquí no se prueba.
        borradorDeA.Texto = string.Empty;
        await SeleccionarFila(cut, "Rechazo del portal");
        borradorDeA.Texto = "Nota de A.";
        await cut.Find(".composer-nota-interna textarea").InputAsync(new ChangeEventArgs { Value = "Nota de A." });
        guardado.SetResult(Result.Exito(Guid.NewGuid()));
        await guardar;

        borradorDeA.Texto.Should().BeEmpty();
        cut.FindComponent<ComposerNotaInterna>().Instance.Borrador.Texto.Should().Be("Nota de A.", "es la que se escribe en B");
        cut.FindComponent<RepartoAdjuntosPanel>().Instance.Ediciones.Should().NotBeSameAs(edicionesDeA, "cada apertura tiene las suyas");
    }

    [Fact]
    public async Task Mientras_se_guarda_una_nota_interna_lo_escrito_despues_se_conserva_y_otro_redactor_no_la_guarda_otra_vez()
    {
        var (escenario, _, _) = DosConversacionesDeLaMismaAgenda();
        var guardado = Retenida();
        var guardados = 0;
        escenario.Interceptar = p =>
        {
            if (p is not CrearNotaInternaConversacionCommand) return null;
            guardados++;
            return guardado.Task;
        };
        var (cut, _) = Renderizar(escenario);
        await SeleccionarFila(cut, "Documentación pendiente");
        await cut.Find(".composer-nota-interna textarea").InputAsync(new ChangeEventArgs { Value = "Primera nota." });
        var guardar = cut.Find(".composer-nota-interna button").ClickAsync(new MouseEventArgs());
        var abierto = cut.FindComponent<ComposerNotaInterna>().Instance;

        // El redactor que se monta al recargar el hilo comparte el borrador con el que está guardando.
        var remontado = Render<ComposerNotaInterna>(p => p
            .Add(x => x.ConversacionId, abierto.ConversacionId).Add(x => x.Borrador, abierto.Borrador));
        remontado.Find("button").HasAttribute("disabled").Should().BeTrue();
        await remontado.Find("textarea").InputAsync(new ChangeEventArgs { Value = "Segunda nota." });
        guardado.SetResult(Result.Exito(Guid.NewGuid()));
        await guardar;

        abierto.Borrador.Texto.Should().Be("Segunda nota.", "solo se vacía lo que se guardó");
        guardados.Should().Be(1);
    }

    private static int SalientesHumanas(ConversacionDetalleDto detalle) =>
        detalle.Mensajes.Count(m => RespuestasSinVer.Cuenta(m.Direccion, m.EsAutomatico));

    /// <summary>
    /// La relectura en sitio asigna el hilo nuevo y aún espera (las macros) antes de pintarlo, con el redactor activo: si se
    /// envía en ese momento, viaja lo que ya se ha pintado, no la respuesta que acaba de llegar y nadie ha visto.
    /// </summary>
    [Fact]
    public async Task Enviar_mientras_se_relee_el_hilo_cuenta_las_respuestas_pintadas_y_no_las_recien_llegadas()
    {
        var conversacion = Conversacion("Documentación pendiente", ClienteRefrielectric);
        var detalle = DetalleDe(conversacion);
        var escenario = new Escenario { Detalle = _ => detalle };
        escenario.Conversaciones.Add(conversacion);
        var (cut, mediador) = Renderizar(escenario);
        await SeleccionarFila(cut, "Documentación pendiente");
        await Escribir(cut, "Recibido, gracias.");
        SalientesHumanas(detalle).Should().Be(0, "control: el hilo pintado no tiene respuestas");

        var macros = Retenida();
        escenario.Interceptar = p => p is ObtenerMacrosQuery ? macros.Task : null;
        detalle = detalle with
        {
            Mensajes = [.. detalle.Mensajes, new MensajeDetalleDto(Guid.NewGuid(), DireccionMensaje.Saliente, CanalConversacion.Correo,
                "equipo@ejemplo.test", "<p>La que acaba de salir.</p>", conversacion.FechaUltimoMensajeUtc, [], null, [])]
        };
        var macrosPedidas = mediador.Enviados.OfType<ObtenerMacrosQuery>().Count();
        var relectura = RecibirMensajeAsync(cut, Guid.NewGuid());
        cut.WaitForAssertion(() => mediador.Enviados.OfType<ObtenerMacrosQuery>().Count().Should().Be(macrosPedidas + 1));
        cut.Markup.Should().NotContain("La que acaba de salir.", "control: la relectura aún no se ha pintado");

        // Al salir, el hilo se vuelve a leer y espera a las mismas macros: el clic no termina hasta soltarlas.
        var envio = Enviar(cut);
        cut.WaitForAssertion(() => mediador.Enviados.OfType<ResponderConversacionCommand>().Should().ContainSingle()
            .Which.SalientesVistos.Should().Be(0, "la respuesta recién llegada no se ha pintado: el servidor la enseñará en vez de enviar"));
        macros.SetResult(Array.Empty<MacroListaDto>());
        await envio;
        await relectura;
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