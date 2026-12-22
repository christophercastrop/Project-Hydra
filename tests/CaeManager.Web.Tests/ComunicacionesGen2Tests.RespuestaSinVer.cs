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
        escenario.AlResponder = orden => HayRespuestaSinVer(detalle, orden.MensajesVistos)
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

        mediador.Enviados.OfType<ResponderConversacionCommand>().Select(c => (c.CuerpoHtml, c.MensajesVistos!.Count))
            .Should().Equal(("Recibido, gracias.", 1), ("Recibido, gracias.", 2));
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
            // Como el servidor: con una respuesta sin ver, no sale; con todas vistas, sale.
            AprobarRecordatorioConversacionCommand orden => HayRespuestaSinVer(detalle, orden.MensajesVistos)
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

        mediador.Enviados.OfType<AprobarRecordatorioConversacionCommand>().Select(c => (c.CuerpoHtml, c.MensajesVistos!.Count))
            .Should().Equal(("Mi texto editado", 1), ("Mi texto editado", 2));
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

    private static bool HayRespuestaSinVer(ConversacionDetalleDto detalle, IReadOnlyCollection<Guid>? vistos) =>
        detalle.Mensajes.Any(m => RespuestasSinVer.Cuenta(m.Direccion, m.EsAutomatico) && !vistos!.Contains(m.Id));

    /// <summary>
    /// El recordatorio de A que no salió avisa cuando ya está abierta B: su texto no puede ocupar el sitio del de B.
    /// </summary>
    [Fact]
    public async Task Un_recordatorio_que_no_sale_tarde_no_deja_su_texto_en_otra_conversacion()
    {
        var (escenario, _, _) = DosConversacionesDeLaMismaAgenda();
        var (cut, _) = Renderizar(escenario);
        await SeleccionarFila(cut, "Documentación pendiente");
        var avisoDeA = cut.FindComponent<RecordatorioPropuesto>().Instance.OnYaContestada;
        await cut.InvokeAsync(() => avisoDeA.InvokeAsync(new RecordatorioPropuesto.Borrador(Guid.NewGuid(), "Con A abierta.")));
        cut.WaitForAssertion(() => cut.FindComponent<RecordatorioPropuesto>().Instance.BorradorConservado!.Texto.Should().Be("Con A abierta.", "control"));

        await SeleccionarFila(cut, "Rechazo del portal");
        await cut.InvokeAsync(() => avisoDeA.InvokeAsync(new RecordatorioPropuesto.Borrador(Guid.NewGuid(), "El de A.")));
        cut.Render();

        cut.FindComponent<RecordatorioPropuesto>().Instance.BorradorConservado.Should().BeNull();
    }

    [Fact]
    public async Task Editar_el_recordatorio_propuesto_se_anuncia_como_respuesta_a_medias()
    {
        var conversacion = Conversacion("Documentación pendiente", ClienteRefrielectric);
        var escenario = new Escenario { Detalle = _ => DetalleDe(conversacion) };
        escenario.Conversaciones.Add(conversacion);
        var propuesta = new RecordatorioPropuestoDto(Guid.NewGuid(), DateTime.UtcNow.AddDays(-3), DateTime.UtcNow.AddHours(-1), "cae@mnorte.example");
        escenario.Interceptar = p => p is ObtenerRecordatorioPropuestoConversacionQuery ? Ya(propuesta) : null;
        var (cut, _) = Renderizar(escenario);
        await SeleccionarFila(cut, "Documentación pendiente");
        cut.WaitForAssertion(() => cut.FindAll(".recordatorio-propuesto").Should().ContainSingle());
        cut.FindComponent<PresenciaEnHilo>().Instance.Escribiendo.Should().BeFalse("control");

        await cut.FindComponent<RecordatorioPropuesto>().FindAll("button").Single(b => b.TextContent.Trim() == "Revisar").ClickAsync(new MouseEventArgs());
        await cut.FindComponent<RecordatorioPropuesto>().Find("textarea").InputAsync(new ChangeEventArgs { Value = "Mi texto editado" });

        cut.WaitForAssertion(() => cut.FindComponent<PresenciaEnHilo>().Instance.Escribiendo.Should().BeTrue());
    }

    /// <summary>La recarga completa vuelve a montar la presencia: lo que se cerró en esta apertura del hilo sigue cerrado.</summary>
    [Fact]
    public async Task La_presencia_recuerda_la_apertura_del_hilo_y_la_olvida_al_abrir_otro()
    {
        var (escenario, _, _) = DosConversacionesDeLaMismaAgenda();
        var (cut, _) = Renderizar(escenario);
        await SeleccionarFila(cut, "Documentación pendiente");
        var antes = cut.FindComponent<PresenciaEnHilo>().Instance;
        var apertura = antes.Apertura;
        apertura.Should().NotBeNull();

        await cut.InvokeAsync(() => cut.FindComponent<RecordatorioPropuesto>().Instance.OnYaContestada
            .InvokeAsync(new RecordatorioPropuesto.Borrador(Guid.NewGuid(), "Texto")));
        cut.WaitForAssertion(() => cut.FindComponent<PresenciaEnHilo>().Instance.Should().NotBeSameAs(antes, "control: la recarga la volvió a montar"));
        cut.FindComponent<PresenciaEnHilo>().Instance.Apertura.Should().BeSameAs(apertura);

        await SeleccionarFila(cut, "Rechazo del portal");
        cut.FindComponent<PresenciaEnHilo>().Instance.Apertura.Should().NotBeSameAs(apertura);
    }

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
        Guid[] pintados = [.. detalle.Mensajes.Select(m => m.Id)];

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
            .Which.MensajesVistos.Should().Equal(pintados, "la respuesta recién llegada no se ha pintado: el servidor la enseñará en vez de enviar"));
        macros.SetResult(Array.Empty<MacroListaDto>());
        await envio;
        await relectura;
    }

    /// <summary>Los otros dos envíos también dicen qué mensajes enseñaba el hilo.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WhatsApp_y_la_continuacion_por_correo_dicen_los_mensajes_vistos(bool ventanaCerrada)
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
            mediador.Enviados.OfType<MigrarConversacionACorreoCommand>().Should().ContainSingle().Which.MensajesVistos.Should().Equal(detalle.Mensajes.Select(m => m.Id));
        }
        else
        {
            await cut.Find(".composer-whatsapp-input").InputAsync(new ChangeEventArgs { Value = "Recibido." });
            await cut.Find(".composer-boton-enviar-circular").ClickAsync(new MouseEventArgs());
            mediador.Enviados.OfType<ResponderConversacionWhatsAppCommand>().Should().ContainSingle().Which.MensajesVistos.Should().Equal(detalle.Mensajes.Select(m => m.Id));
        }
    }
}