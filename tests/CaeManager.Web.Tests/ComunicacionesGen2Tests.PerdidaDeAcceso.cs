using Bunit;
using CaeManager.Application.Centros.Queries.ObtenerCentrosParaSelector;
using CaeManager.Application.Common;
using CaeManager.Application.Comunicaciones.AlertasCriticas;
using CaeManager.Application.Comunicaciones.Commands.CrearNotaInternaConversacion;
using CaeManager.Application.Comunicaciones.Queries.DetectarActualizacionDocumentoDesdeAdjunto;
using CaeManager.Application.Comunicaciones.Queries.ObtenerConversacionPorId;
using CaeManager.Application.Comunicaciones.Queries.ObtenerFormatosRequeridosCentro;
using CaeManager.Application.Comunicaciones.Queries.ObtenerIntencionConversacion;
using CaeManager.Application.Comunicaciones.Queries.ObtenerNotasInternasConversacion;
using CaeManager.Application.Comunicaciones.Queries.ObtenerRecordatorioPropuestoConversacion;
using CaeManager.Application.Comunicaciones.Queries.ObtenerRepartoAdjuntos;
using CaeManager.Application.Comunicaciones.Queries.ObtenerRespuestaSugerida;
using CaeManager.Application.Empresas.Queries.ObtenerEmpresasParaSelector;
using CaeManager.Application.Telemetria.Queries.ObtenerTiempoGestionConversacion;
using CaeManager.Domain.Common;
using CaeManager.Domain.Comunicaciones;
using CaeManager.Domain.Incidencias;
using CaeManager.Web.Components.DesignSystem;
using CaeManager.Web.Features.Comunicaciones.Components;
using CaeManager.Web.Features.Comunicaciones.Pages;
using FluentAssertions;
using MediatR;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;

namespace CaeManager.Web.Tests;

/// <summary>
/// La Bandeja descubre que la persona ya no alcanza la Conversación abierta: deja de enseñarla en ese momento, por la vía que sea,
/// y conserva lo que ella estaba escribiendo. No observa la autorización, que es de los handlers.
/// </summary>
public partial class ComunicacionesGen2Tests
{
    private const string AsuntoPerdido = "Documentación pendiente";
    private const string AvisoSinAcceso = "Ya no tienes acceso a esta conversación";

    private static readonly Error ConversacionNoEncontrada = Error.Crear("Conversacion.NoEncontrada", "No encontramos esta conversación.");

    /// <summary>El rechazo con el tipo que espera cada Command (<c>Result</c> o <c>Result&lt;T&gt;</c>); null si es una lectura.</summary>
    private static Task<object?>? Rechazar(object peticion, Error error)
    {
        var respuesta = peticion.GetType().GetInterfaces()
            .Single(i => i.IsGenericType && i.GetGenericTypeDefinition() == typeof(IRequest<>)).GetGenericArguments()[0];
        if (respuesta == typeof(Result)) return Ya(Result.Fallo(error));
        if (!respuesta.IsGenericType || respuesta.GetGenericTypeDefinition() != typeof(Result<>)) return null;
        return Ya(typeof(Result).GetMethods().Single(m => m.Name == nameof(Result.Fallo) && m.IsGenericMethodDefinition)
            .MakeGenericMethod(respuesta.GetGenericArguments()[0]).Invoke(null, [error]));
    }

    private static Task EscribirNotaAsync(IRenderedComponent<Bandeja> cut, string texto) =>
        cut.Find(".composer-nota-interna textarea").InputAsync(new ChangeEventArgs { Value = texto });

    private static string? TextoRescatado(IRenderedComponent<Bandeja> cut, string clase) =>
        cut.FindAll($".hilo-sin-acceso-{clase} textarea").SingleOrDefault() is { } campo
            ? campo.GetAttribute("value") ?? campo.TextContent
            : null;

    private void DebeEstarCerradaSinContenido(IRenderedComponent<Bandeja> cut)
    {
        cut.WaitForAssertion(() => cut.Find(".hilo-sin-acceso[role='alert']").TextContent.Should().Contain(AvisoSinAcceso));
        cut.FindAll(".bandeja-centro-titulo h2").Should().BeEmpty();
        cut.FindComponents<UnifiedTimeline>().Should().BeEmpty();
        cut.FindAll(".bandeja-cliente").Should().BeEmpty("la ficha del Cliente empresarial también es de la conversación");
        cut.Markup.Should().NotContain(AsuntoPerdido, "tampoco queda su fila en la lista")
            .And.NotContain("carmen.ruiz@refrielectric.es").And.NotContain("Adjunto la documentación.");
        Services.GetRequiredService<NavigationManager>().Uri.Should().NotContain("conversacion=");
    }

    private static void DebeSeguirAbierta(IRenderedComponent<Bandeja> cut)
    {
        cut.Find(".bandeja-centro-titulo h2").TextContent.Should().Contain(AsuntoPerdido);
        cut.FindAll(".hilo-sin-acceso").Should().BeEmpty();
    }

    // ---------------------------------------------------------------- operaciones de la página

    public static TheoryData<string, object[]> OperacionesSobreLaConversacion() => new()
    {
        { "CambiarPrioridadAsync", ["Urgente"] },
        { "CambiarEstadoAsync", [EstadoConversacion.Pendiente] },
        { "CambiarEjecutivoAsync", [Guid.NewGuid().ToString()] },
        { "VincularConversacionAsync", [Guid.NewGuid()] },
        { "AplicarMacro", [Guid.NewGuid().ToString()] },
        { "AsignarClienteTriageAsync", [] },
        { "EnviarAsync", [Guid.NewGuid(), "carmen.ruiz@refrielectric.es", false] },
        { "EnviarFallbackCorreoAsync", [] },
    };

    [Theory]
    [MemberData(nameof(OperacionesSobreLaConversacion))]
    public async Task Una_operacion_rechazada_porque_ya_no_se_alcanza_la_conversacion_la_cierra_y_conserva_la_respuesta(string operacion, object[] argumentos)
    {
        var escenario = new Escenario();
        var conversacion = Conversacion(AsuntoPerdido, operacion == "AsignarClienteTriageAsync" ? null : ClienteRefrielectric);
        escenario.Conversaciones.Add(conversacion);
        var detalle = DetalleDe(conversacion);
        escenario.Detalle = _ => detalle;
        var (cut, mediador) = Renderizar(escenario);
        await SeleccionarFila(cut, AsuntoPerdido);
        if (operacion == "AsignarClienteTriageAsync") await ElegirClienteEmpresarialAsync(cut);
        await Escribir(cut, "Lo que estaba escribiendo");
        if (operacion == "EnviarFallbackCorreoAsync") FijarCampoPrivado(cut, "_emailFallback", "otra@refrielectric.es");
        var lecturas = DetallesPedidos(mediador, conversacion.Id);
        escenario.Interceptar = p => Rechazar(p, ConversacionNoEncontrada);

        await InvocarPrivado(cut, operacion, argumentos);

        DebeEstarCerradaSinContenido(cut);
        DetallesPedidos(mediador, conversacion.Id).Should().Be(lecturas, "el servidor ya lo ha dicho: preguntar otra vez podría fallar y dejarla a la vista");
        TextoRescatado(cut, "respuesta").Should().Be("Lo que estaba escribiendo");
        TextoRescatado(cut, "nota").Should().BeNull();
        cut.Markup.Should().NotContain("otra@refrielectric.es", "el destinatario no se conserva");
    }

    public static TheoryData<string, object[], string> OperacionesSobreAlgoDeLaConversacion() => new()
    {
        { "DescartarSugerenciaVisitaAsync", [Guid.NewGuid()], "SugerenciaVisitaCorreo.NoEncontrada" },
        { "DescartarSugerenciaGestionAsync", [Guid.NewGuid()], "SugerenciaGestionCorreo.NoEncontrada" },
        { "ConfirmarRuidoAsync", [Guid.NewGuid()], "ClasificacionRuidoMensaje.NoEncontrada" },
        { "GenerarGestionesDesdeSugerenciaAsync", [Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid()], "Conversacion.NoEncontrada" },
        { "AsignarClienteTriageAsync", [], "Cliente.NoEncontrado" },
    };

    [Theory]
    [MemberData(nameof(OperacionesSobreAlgoDeLaConversacion))]
    public async Task Un_no_encontrado_de_algo_de_la_conversacion_solo_la_cierra_si_al_releerla_ya_no_se_alcanza(string operacion, object[] argumentos, string codigo)
    {
        foreach (var conAcceso in new[] { true, false })
        {
            await using var contexto = new ComunicacionesGen2Tests();
            await contexto.ComprobarNoEncontradoAsync(operacion, argumentos, codigo, conAcceso);
        }
    }

    private async Task ComprobarNoEncontradoAsync(string operacion, object[] argumentos, string codigo, bool conAcceso)
    {
        var escenario = new Escenario();
        var conversacion = Conversacion(AsuntoPerdido, operacion == "AsignarClienteTriageAsync" ? null : ClienteRefrielectric);
        escenario.Conversaciones.Add(conversacion);
        var detalle = DetalleDe(conversacion);
        escenario.Detalle = _ => detalle;
        var (cut, mediador) = Renderizar(escenario);
        await SeleccionarFila(cut, AsuntoPerdido);
        if (operacion == "AsignarClienteTriageAsync") await ElegirClienteEmpresarialAsync(cut);
        await Escribir(cut, "Lo que estaba escribiendo");
        var lecturas = DetallesPedidos(mediador, conversacion.Id);
        escenario.Interceptar = p => p is ObtenerConversacionPorIdQuery && !conAcceso
            ? Ya(null)
            : Rechazar(p, Error.Crear(codigo, "No lo encontramos."));

        await InvocarPrivado(cut, operacion, argumentos);

        DetallesPedidos(mediador, conversacion.Id).Should().Be(lecturas + 1);
        HayToast(this, "No lo encontramos.").Should().BeTrue("el motivo del rechazo se dice igual");
        if (conAcceso)
        {
            DebeSeguirAbierta(cut);
            cut.FindComponent<ComposerBar>().Instance.Texto.Should().Be("Lo que estaba escribiendo");
            return;
        }
        DebeEstarCerradaSinContenido(cut);
        TextoRescatado(cut, "respuesta").Should().Be("Lo que estaba escribiendo");
    }

    [Fact]
    public async Task Si_la_relectura_tras_un_no_encontrado_falla_por_la_red_la_conversacion_no_se_cierra_ni_se_anuncia_perdida()
    {
        var (escenario, _, _) = HiloAbierto();
        var (cut, _) = Renderizar(escenario);
        await SeleccionarFila(cut, AsuntoPerdido);
        await Escribir(cut, "Lo que estaba escribiendo");
        await EscribirNotaAsync(cut, "Mi nota");
        escenario.Interceptar = p => p is ObtenerConversacionPorIdQuery
            ? Task.FromException<object?>(new InvalidOperationException("sin conexión"))
            : Rechazar(p, Error.Crear("SugerenciaVisitaCorreo.NoEncontrada", "No lo encontramos."));

        await InvocarPrivado(cut, "DescartarSugerenciaVisitaAsync", Guid.NewGuid());

        DebeSeguirAbierta(cut);
        cut.FindComponent<ComposerBar>().Instance.Texto.Should().Be("Lo que estaba escribiendo");
        cut.FindComponent<ComposerNotaInterna>().Instance.TextoSinGuardar.Should().Be("Mi nota");
    }

    [Fact]
    public async Task Un_conflicto_de_version_con_acceso_no_pierde_la_respuesta_ni_la_nota_y_sin_acceso_cierra()
    {
        var (escenario, _, cambiar) = HiloSinClienteEmpresarial();
        var (cut, _) = Renderizar(escenario);
        await SeleccionarFila(cut, "Sin identificar");
        await ElegirClienteEmpresarialAsync(cut);
        await Escribir(cut, "Respuesta a medias");
        await EscribirNotaAsync(cut, "Nota a medias");
        cambiar();

        await PulsarAsignarAsync(cut);

        cut.FindAll(".hilo-sin-acceso").Should().BeEmpty();
        cut.FindComponent<ComposerBar>().Instance.Texto.Should().Be("Respuesta a medias");
        cut.FindComponent<ComposerNotaInterna>().Instance.TextoSinGuardar.Should().Be("Nota a medias");

        await ElegirClienteEmpresarialAsync(cut);
        cambiar();
        var conAcceso = escenario.Interceptar;
        escenario.Interceptar = p => p is ObtenerConversacionPorIdQuery ? Ya(null) : conAcceso(p);
        await PulsarAsignarAsync(cut);

        DebeEstarCerradaSinContenido(cut);
        TextoRescatado(cut, "respuesta").Should().Be("Respuesta a medias");
        TextoRescatado(cut, "nota").Should().Be("Nota a medias");
    }

    [Fact]
    public async Task Asignarla_a_otra_persona_y_dejar_de_alcanzarla_la_cierra()
    {
        var (escenario, _, cambiar) = HiloAbierto();
        var (cut, _) = Renderizar(escenario);
        await SeleccionarFila(cut, AsuntoPerdido);
        var hilo = escenario.Interceptar;
        escenario.Interceptar = p => p is CaeManager.Application.Comunicaciones.Commands.AsignarEjecutivoConversacion.AsignarEjecutivoConversacionCommand
            ? Ya(Result.Exito())
            : hilo(p);
        cambiar(null);
        escenario.Conversaciones.Clear();

        await InvocarPrivado(cut, "CambiarEjecutivoAsync", Guid.NewGuid().ToString());

        DebeEstarCerradaSinContenido(cut);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Un_adjunto_no_encontrado_al_actualizar_la_documentacion_cierra_el_modal_y_la_conversacion_sin_acceso(bool alAplicar)
    {
        var (escenario, a, _, _) = TresConversacionesConAdjunto();
        escenario.Interceptar = InterceptarDocumento;
        var (cut, _) = Renderizar(escenario);
        await SeleccionarFila(cut, a.Asunto);
        if (alAplicar) await AbrirYRellenarModalDocumentoAsync(cut);
        escenario.Interceptar = p => p switch
        {
            ObtenerConversacionPorIdQuery => Ya(null),
            ObtenerEmpresasParaSelectorQuery => InterceptarDocumento(p),
            _ => Rechazar(p, Error.Crear("Adjunto.NoEncontrado", "No encontramos este adjunto.")),
        };

        if (alAplicar) await InvocarPrivado(cut, "AplicarActualizacionDocumentoAsync");
        else await InvocarPrivado(cut, "AbrirActualizarDocumentoAsync", AdjuntoId);

        cut.WaitForAssertion(() => cut.FindAll(".hilo-sin-acceso").Should().ContainSingle());
        cut.FindAll(".modal-actualizar-documento-formulario").Should().BeEmpty();
        ((bool)Campo(cut, "_modalActualizarDocumentoVisible")!).Should().BeFalse();
        cut.FindAll(".bandeja-centro-titulo h2").Should().BeEmpty();
    }

    // ---------------------------------------------------------------- relecturas

    [Fact]
    public async Task Un_aviso_de_mensaje_que_descubre_la_perdida_conserva_por_separado_la_respuesta_y_la_nota_interna()
    {
        var (escenario, _, cambiar) = HiloAbierto();
        var (cut, _) = Renderizar(escenario);
        await SeleccionarFila(cut, AsuntoPerdido);
        await Escribir(cut, "Para el interlocutor");
        await EscribirNotaAsync(cut, "Solo para el equipo");
        cambiar(null);
        escenario.Conversaciones.Clear();

        await RecibirMensajeAsync(cut, Guid.NewGuid());

        DebeEstarCerradaSinContenido(cut);
        TextoRescatado(cut, "respuesta").Should().Be("Para el interlocutor");
        TextoRescatado(cut, "nota").Should().Be("Solo para el equipo");
        cut.Find(".hilo-sin-acceso-nota").TextContent.Should().Contain("nota interna").And.Contain("solo para el equipo");
        cut.Find(".hilo-sin-acceso-respuesta").TextContent.Should().NotContain("Solo para el equipo");
    }

    [Fact]
    public async Task Una_recarga_que_desmonta_el_editor_tampoco_pierde_la_nota_si_descubre_la_perdida()
    {
        var (escenario, _, cambiar) = HiloAbierto();
        var (cut, _) = Renderizar(escenario);
        await SeleccionarFila(cut, AsuntoPerdido);
        await EscribirNotaAsync(cut, "Nota a medias");
        cambiar(null);

        await InvocarPrivado(cut, "CargarDetalleAsync");

        DebeEstarCerradaSinContenido(cut);
        TextoRescatado(cut, "nota").Should().Be("Nota a medias");
        TextoRescatado(cut, "respuesta").Should().BeNull();
    }

    [Fact]
    public async Task Guardar_una_nota_y_no_ver_ninguna_vuelve_a_mirar_si_se_alcanza_la_conversacion()
    {
        var (escenario, _, cambiar) = HiloAbierto();
        var hilo = escenario.Interceptar;
        escenario.Interceptar = p => p is CrearNotaInternaConversacionCommand ? Ya(Result.Exito(Guid.NewGuid())) : hilo(p);
        var (cut, mediador) = Renderizar(escenario);
        await SeleccionarFila(cut, AsuntoPerdido);
        cambiar(null);

        await AccionarAsync(cut, "nota");

        mediador.Enviados.OfType<CrearNotaInternaConversacionCommand>().Should().ContainSingle();
        DebeEstarCerradaSinContenido(cut);
        TextoRescatado(cut, "nota").Should().BeNull("la nota se guardó: no está a medias");
    }

    [Fact]
    public async Task Si_no_se_sabe_si_la_nota_se_guardo_se_dice_y_el_texto_sigue_en_el_editor()
    {
        var (escenario, _, _) = HiloAbierto();
        var hilo = escenario.Interceptar;
        escenario.Interceptar = p => p is CrearNotaInternaConversacionCommand
            ? Task.FromException<object?>(new ConfirmacionDeComandoInciertaException(new TimeoutException()))
            : hilo(p);
        var (cut, _) = Renderizar(escenario);
        await SeleccionarFila(cut, AsuntoPerdido);

        await AccionarAsync(cut, "nota");

        Services.GetRequiredService<ToastService>().Mensajes.Should().ContainSingle()
            .Which.Mensaje.Should().StartWith("No sabemos si la nota interna se ha guardado.");
        ((string)CampoDe(cut.FindComponent<ComposerNotaInterna>().Instance, "_texto")!).Should().Be("Nota a medias");
    }

    private static object? CampoDe(object instancia, string nombre) =>
        instancia.GetType().GetField(nombre, System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.GetValue(instancia);

    [Fact]
    public async Task Un_enlace_a_una_conversacion_que_nunca_se_llego_a_ver_no_dice_que_se_ha_perdido()
    {
        var escenario = new Escenario();
        var (cut, _) = Renderizar(escenario, $"comunicaciones?conversacion={Guid.NewGuid()}");

        cut.WaitForAssertion(() => ((bool)Campo(cut, "_cargandoDetalle")!).Should().BeFalse());
        cut.FindAll(".hilo-sin-acceso").Should().BeEmpty();
    }

    // ---------------------------------------------------------------- el aviso y lo conservado

    [Fact]
    public async Task Una_sugerencia_de_Vega_insertada_sin_editar_no_se_conserva_como_texto_de_la_persona()
    {
        var (escenario, detalle) = EscenarioConSugerencia();
        var (cut, _) = Renderizar(escenario);
        await SeleccionarFila(cut, AsuntoPerdido);
        await Boton(cut, ".rs-bloque button", "Insertar para revisar").ClickAsync(new MouseEventArgs());
        cut.FindComponent<ComposerBar>().Instance.Texto.Should().Contain("Recibimos la documentación", "control: está en el redactor");
        escenario.Interceptar = p => p is ObtenerConversacionPorIdQuery ? Ya(null) : null;

        await RecibirMensajeAsync(cut, detalle.Id);

        cut.WaitForAssertion(() => cut.Find(".hilo-sin-acceso").TextContent.Should().Contain("no se ha conservado"));
        TextoRescatado(cut, "respuesta").Should().BeNull();
        cut.Markup.Should().NotContain("Recibimos la documentación");
    }

    [Fact]
    public async Task Descartar_el_texto_vuelve_a_la_bandeja_y_abrir_otra_conversacion_no_arrastra_nada()
    {
        var (escenario, a, b, _) = TresConversaciones();
        var (cut, _) = Renderizar(escenario);
        await SeleccionarFila(cut, a.Asunto);
        await Escribir(cut, "De la primera");
        await EscribirNotaAsync(cut, "Nota de la primera");
        escenario.Interceptar = p => p is ObtenerConversacionPorIdQuery q && q.Id == a.Id ? Ya(null) : null;
        await RecibirMensajeAsync(cut, Guid.NewGuid());
        cut.WaitForAssertion(() => cut.FindAll(".hilo-sin-acceso").Should().ContainSingle());

        await Boton(cut, ".bandeja-centro .hilo-editor-pie button", "Descartar el texto y volver a la lista").ClickAsync(new MouseEventArgs());

        cut.FindAll(".hilo-sin-acceso").Should().BeEmpty();
        ((bool)typeof(Bandeja).GetProperty("HayCambiosSinGuardar", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .GetValue(cut.Instance)!).Should().BeFalse("no queda nada a medias por lo que preguntar");
        await InvocarPrivado(cut, "SeleccionarConversacionAsync", b.Id);
        cut.WaitForAssertion(() => TituloAbierto(cut).Should().Be(b.Asunto));
        cut.FindComponent<ComposerBar>().Instance.Texto.Should().BeNullOrEmpty();
        cut.FindComponent<ComposerNotaInterna>().Instance.TextoSinGuardar.Should().BeEmpty();
    }

    [Fact]
    public async Task Un_rechazo_que_llega_con_otra_conversacion_abierta_no_la_cierra()
    {
        var (escenario, a, b, _) = TresConversaciones();
        var retenida = Retenida();
        escenario.Interceptar = p => p is CaeManager.Application.Comunicaciones.Commands.CambiarPrioridadConversacion.CambiarPrioridadConversacionCommand
            ? retenida.Task : null;
        var (cut, mediador) = Renderizar(escenario);
        await SeleccionarFila(cut, a.Asunto);
        var cambio = InvocarPrivado(cut, "CambiarPrioridadAsync", "Urgente");
        await AbrirPorIdAsync(cut, b);
        var lecturas = DetallesPedidos(mediador, b.Id);

        await cut.InvokeAsync(() => retenida.SetResult(Result.Fallo(ConversacionNoEncontrada)));
        await cambio;

        TituloAbierto(cut).Should().Be(b.Asunto);
        cut.FindAll(".hilo-sin-acceso").Should().BeEmpty();
        DetallesPedidos(mediador, b.Id).Should().Be(lecturas);
    }

    // ---------------------------------------------------------------- los componentes del hilo avisan; la página decide

    public static TheoryData<string, string> RechazosConcluyentes() => new()
    {
        { "nota", "Conversacion.NoEncontrada" },
        { "intencion", "Conversacion.NoEncontrada" },
        { "sugerencia", "Conversacion.NoEncontrada" },
        { "recordatorio", "Conversacion.NoEncontrada" },
        { "reparto", "Conversacion.NoEncontrada" },
        { "visor", "Conversacion.NoEncontrada" },
        { "division", "Conversacion.NoEncontrada" },
        { "alerta", "Conversacion.NoEncontrada" },
        { "medidor", "TiempoGestion.ConversacionNoEncontrada" },
        { "notafija", "Conversacion.NoEncontrada" },
        { "prioridad", "Conversacion.NoEncontrada" },
        { "documentacion", "Conversacion.NoEncontrada" },
    };

    /// <summary>El servidor ya lo ha dicho: se cierra aunque a partir del rechazo no responda ninguna lectura más.</summary>
    [Theory]
    [MemberData(nameof(RechazosConcluyentes))]
    public async Task Un_rechazo_concluyente_en_el_hilo_lo_cierra_sin_leer_nada_mas(string componente, string codigo)
    {
        var (cut, escenario, mediador, id) = await AbrirConTodosLosComponentesAsync(componente);
        var lecturas = DetallesPedidos(mediador, id);
        var rechazada = false;
        escenario.Interceptar = p =>
        {
            if (rechazada) return Task.FromException<object?>(new InvalidOperationException("sin conexión"));
            if (RespuestaDeComponente(p, id, componente) is { } lectura) return lectura;
            var rechazo = Rechazar(p, Error.Crear(codigo, "No lo encontramos."));
            rechazada = rechazo is not null;
            return rechazo;
        };

        await AccionarAsync(cut, componente);

        rechazada.Should().BeTrue("control: la operación se envió");
        DebeEstarCerradaSinContenido(cut);
        cut.FindAll("[role='dialog']").Should().BeEmpty("el visor, el asistente y los formularios de la conversación se retiran con ella");
        DetallesPedidos(mediador, id).Should().Be(lecturas);
        TextoRescatado(cut, "nota").Should().Be(componente == "nota" ? "Nota a medias" : null);
    }

    public static TheoryData<string, string, bool> RechazosAmbiguos()
    {
        var datos = new TheoryData<string, string, bool>();
        foreach (var conAcceso in new[] { true, false })
        {
            datos.Add("sugerencia", "Sugerencia.NoEncontrada", conAcceso);
            datos.Add("recordatorio", "Recordatorio.NoEncontrado", conAcceso);
            datos.Add("reparto", "Adjunto.NoEncontrado", conAcceso);
            datos.Add("visor", "Adjunto.NoEncontrado", conAcceso);
            datos.Add("division", "Adjunto.NoEncontrado", conAcceso);
            datos.Add("alerta", "AlertaCritica.SinPermiso", conAcceso);
            datos.Add("incidencia", "Incidencia.CentroNoEncontrado", conAcceso);
            datos.Add("notafija", "ContactoAgenda.SinAcceso", conAcceso);
            datos.Add("prioridad", "Centro.NoEncontrado", conAcceso);
            datos.Add("documentacion", "Adjunto.NoEncontrado", conAcceso);
        }
        return datos;
    }

    [Theory]
    [MemberData(nameof(RechazosAmbiguos))]
    public async Task Un_rechazo_ambiguo_en_el_hilo_lo_relee_una_vez_y_solo_lo_cierra_sin_acceso(string componente, string codigo, bool conAcceso)
    {
        var (cut, escenario, mediador, id) = await AbrirConTodosLosComponentesAsync(componente);
        var lecturas = DetallesPedidos(mediador, id);
        escenario.Interceptar = p => p is ObtenerConversacionPorIdQuery
            ? conAcceso ? null : Ya(null)
            : RespuestaDeComponente(p, id, componente) ?? Rechazar(p, Error.Crear(codigo, "No lo encontramos."));

        await AccionarAsync(cut, componente);

        cut.WaitForAssertion(() => DetallesPedidos(mediador, id).Should().Be(lecturas + 1));
        if (conAcceso)
        {
            DebeSeguirAbierta(cut);
            return;
        }
        DebeEstarCerradaSinContenido(cut);
        cut.FindAll("[role='dialog']").Should().BeEmpty();
    }

    [Theory]
    [InlineData("nota")]
    [InlineData("intencion")]
    [InlineData("sugerencia")]
    [InlineData("recordatorio")]
    [InlineData("reparto")]
    [InlineData("visor")]
    [InlineData("division")]
    [InlineData("alerta")]
    [InlineData("incidencia")]
    [InlineData("medidor")]
    [InlineData("notafija")]
    [InlineData("prioridad")]
    [InlineData("documentacion")]
    public async Task Un_rechazo_que_no_habla_del_acceso_no_relee_la_conversacion(string componente)
    {
        var (cut, escenario, mediador, id) = await AbrirConTodosLosComponentesAsync(componente);
        var lecturas = DetallesPedidos(mediador, id);
        var enviados = mediador.Enviados.Count;
        var codigo = componente == "intencion" ? "IntencionConversacion.NoEncontrada" : "Prueba.NoValido";
        escenario.Interceptar = p => RespuestaDeComponente(p, id, componente) ?? Rechazar(p, Error.Crear(codigo, "No se puede."));

        await AccionarAsync(cut, componente);

        mediador.Enviados.Count.Should().BeGreaterThan(enviados, "control: la operación se envió");
        DetallesPedidos(mediador, id).Should().Be(lecturas);
        DebeSeguirAbierta(cut);
    }

    [Fact]
    public async Task El_aviso_de_un_componente_sobre_otra_conversacion_no_toca_la_abierta()
    {
        var (cut, escenario, mediador, id) = await AbrirConTodosLosComponentesAsync();
        var lecturas = mediador.Enviados.OfType<ObtenerConversacionPorIdQuery>().Count();
        escenario.Interceptar = p => p is ObtenerConversacionPorIdQuery ? Ya(null) : RespuestaDeComponente(p, id);
        EventCallback<RechazoDeAcceso>[] avisos =
        [
            cut.FindComponent<ComposerNotaInterna>().Instance.OnAccesoRechazado,
            cut.FindComponent<PanelIntencionConversacion>().Instance.OnAccesoRechazado,
            cut.FindComponent<RespuestaSugeridaPanel>().Instance.OnAccesoRechazado,
            cut.FindComponent<RecordatorioPropuesto>().Instance.OnAccesoRechazado,
            cut.FindComponent<RepartoAdjuntosPanel>().Instance.OnAccesoRechazado,
            cut.FindComponent<AlertaCriticaConversacionPanel>().Instance.OnAccesoRechazado,
            cut.FindComponent<MedidorTiempoGestion>().Instance.OnAccesoRechazado,
            cut.FindComponent<NotaFijaContacto>().Instance.OnAccesoRechazado,
        ];

        foreach (var aviso in avisos)
        {
            aviso.HasDelegate.Should().BeTrue();
            await cut.InvokeAsync(() => aviso.InvokeAsync(new RechazoDeAcceso(Guid.NewGuid(), Concluyente: true)));
            await cut.InvokeAsync(() => aviso.InvokeAsync(new RechazoDeAcceso(Guid.NewGuid(), Concluyente: false)));
        }

        mediador.Enviados.OfType<ObtenerConversacionPorIdQuery>().Should().HaveCount(lecturas);
        DebeSeguirAbierta(cut);
    }

    private static readonly Guid AdjuntoDelReparto = Guid.NewGuid();

    /// <summary>La del hilo pintado y la de su recordatorio: con versiones distintas no se podría aprobar.</summary>
    private static readonly Guid VersionDelHilo = Guid.NewGuid();

    /// <summary>
    /// Las lecturas de los componentes del hilo, con algo que accionar en cada uno. La alerta (que abre su modal al entrar), el medidor
    /// y los Centros solo están en el caso que los acciona.
    /// </summary>
    private static Task<object?>? RespuestaDeComponente(object peticion, Guid conversacionId, string? componente = null) => peticion switch
    {
        ObtenerIntencionConversacionQuery => Ya(new IntencionConversacionDto(
            IntencionCae.ConsultaRequisitos, IntencionCae.ConsultaRequisitos, ConfianzaIntencion.Alta, false, null, null)),
        ObtenerRecordatorioPropuestoConversacionQuery => Ya(new RecordatorioPropuestoDto(
            conversacionId, DateTime.UtcNow.AddDays(-3), DateTime.UtcNow.AddDays(-1), VersionDelHilo, "carmen.ruiz@refrielectric.es")),
        ObtenerRepartoAdjuntosQuery => Ya(new List<AdjuntoRepartoDto>
        {
            new(AdjuntoDelReparto, Guid.NewGuid(), "seguro.pdf", "application/pdf", 1234, EstadoRepartoAdjunto.Pendiente, null, null, null, null, null, null, null, null),
            new(OtroAdjuntoDelReparto, Guid.NewGuid(), "dni.pdf", "application/pdf", 1234, EstadoRepartoAdjunto.Pendiente, null, null, null, null, null, null, null, null),
        }),
        ObtenerEmpresasParaSelectorQuery => Ya(new List<EmpresaSelectorDto> { new(Guid.NewGuid(), "Instalaciones Norte S.L.") }),
        ObtenerAlertaCriticaQuery when componente is "alerta" or "incidencia" => Ya(new AlertaCriticaDto(
            AlertaDelHilo, "Trabajador sin curso de altura en cubierta", EstadoAlertaCritica.Pendiente, true, null, null)),
        ObtenerTiempoGestionConversacionQuery when componente == "medidor" => Ya(new TiempoGestionConversacionDto(true, 0, 3600)),
        ObtenerCentrosParaSelectorQuery or ObtenerFormatosRequeridosCentroQuery when componente == "prioridad" => CentrosPorCliente(peticion),
        _ => null,
    };

    private static readonly Guid OtroAdjuntoDelReparto = Guid.NewGuid();
    private static readonly Guid AlertaDelHilo = Guid.NewGuid();

    /// <summary>El reloj del sistema, adelantable: el medidor cuenta segundos enteros y no registra un tramo de cero.</summary>
    private sealed class RelojAdelantable : TimeProvider
    {
        public TimeSpan Adelanto { get; set; }
        public override DateTimeOffset GetUtcNow() => base.GetUtcNow() + Adelanto;
    }

    private async Task<(IRenderedComponent<Bandeja> Cut, Escenario Escenario, MediadorControlado Mediador, Guid Id)> AbrirConTodosLosComponentesAsync(
        string? componente = null)
    {
        Services.AddSingleton<TimeProvider>(new RelojAdelantable());
        var escenario = new Escenario { NotaContacto = NotaDeCarmen() };
        var conversacion = Conversacion(AsuntoPerdido, ClienteRefrielectric, estado: EstadoConversacion.EsperandoRespuestaExterna);
        escenario.Conversaciones.Add(conversacion);
        var detalle = (componente == "documentacion" ? ConAdjuntoTc2(DetalleDe(conversacion)) : DetalleDe(conversacion)) with { Version = VersionDelHilo };
        escenario.Detalle = _ => detalle;
        escenario.Sugerencia = PropuestaPara(detalle);
        escenario.Interceptar = p => RespuestaDeComponente(p, conversacion.Id, componente);
        var (cut, mediador) = Renderizar(escenario, medidorActivo: componente == "medidor");
        await SeleccionarFila(cut, AsuntoPerdido);
        cut.WaitForAssertion(() => cut.FindAll("button[aria-label='Más acciones de seguro.pdf']").Should().ContainSingle());
        cut.WaitForAssertion(() => cut.FindAll(".nota-fija").Should().ContainSingle());
        return (cut, escenario, mediador, conversacion.Id);
    }

    private async Task AccionarAsync(IRenderedComponent<Bandeja> cut, string componente)
    {
        switch (componente)
        {
            case "nota":
                await EscribirNotaAsync(cut, "Nota a medias");
                await cut.Find(".composer-nota-interna .composer-acciones button").ClickAsync(new MouseEventArgs());
                break;
            case "intencion":
                await cut.FindComponent<ChipIntencionCae>().FindAll("button").Single(b => b.TextContent.Trim() == "Confirmar").ClickAsync(new MouseEventArgs());
                break;
            case "sugerencia":
                await cut.FindComponent<RespuestaSugeridaPanel>().FindAll("button").Single(b => b.TextContent.Trim() == "Descartar").ClickAsync(new MouseEventArgs());
                break;
            case "recordatorio":
                await cut.FindComponent<RecordatorioPropuesto>().FindAll("button").Single(b => b.TextContent.Trim() == "Revisar").ClickAsync(new MouseEventArgs());
                await cut.FindComponent<RecordatorioPropuesto>().FindAll(".drawer-pie button").Single(b => b.TextContent.Trim() == "Aprobar y enviar").ClickAsync(new MouseEventArgs());
                break;
            case "reparto":
                await PulsarEnElMenuDelAdjuntoAsync(cut, "Ignorar adjunto");
                break;
            case "visor":
                await Boton(cut, "button", "Revisar todos los adjuntos").ClickAsync(new MouseEventArgs());
                await cut.FindComponent<PanelRevisionAdjunto>().FindAll("button").Single(b => b.TextContent.Trim() == "Rechazar documento").ClickAsync(new MouseEventArgs());
                await cut.FindComponent<PanelRevisionAdjunto>().Find("textarea").InputAsync(new ChangeEventArgs { Value = "Está caducado." });
                await cut.FindComponent<PanelRevisionAdjunto>().FindAll("button.vz-acc").First(b => b.TextContent.Trim() == "Rechazar documento").ClickAsync(new MouseEventArgs());
                break;
            case "division":
                // El asistente lee el PDF al abrirse: el rechazo llega ahí.
                await PulsarEnElMenuDelAdjuntoAsync(cut, "Dividir PDF");
                break;
            case "alerta":
                await cut.FindComponent<AlertaCriticaModal>().InvokeAsync(() => cut.FindComponent<AlertaCriticaModal>().Instance.OnNoEsCritica.InvokeAsync());
                break;
            case "incidencia":
                await cut.FindComponent<AlertaCriticaModal>().InvokeAsync(() => cut.FindComponent<AlertaCriticaModal>().Instance.OnRegistrar.InvokeAsync(
                    new AlertaCriticaModal.DatosIncidencia(CentroNorteId, null, TipoIncidencia.Accidente, GravedadIncidencia.Leve)));
                break;
            case "medidor":
                ((RelojAdelantable)Services.GetRequiredService<TimeProvider>()).Adelanto = TimeSpan.FromSeconds(30);
                await cut.FindComponent<MedidorTiempoGestion>().Find("button").ClickAsync(new MouseEventArgs());
                break;
            case "notafija":
                await Boton(cut, ".nota-fija button", "Editar").ClickAsync(new MouseEventArgs());
                await cut.Find(".nota-fija-area").InputAsync(new ChangeEventArgs { Value = "Llamar por la tarde." });
                await Boton(cut, ".nota-fija button", "Guardar nota fija").ClickAsync(new MouseEventArgs());
                break;
            case "prioridad":
                await cut.Find(".composer-correo-prellenados select").ChangeAsync(new ChangeEventArgs { Value = CentroNorteId.ToString() });
                await Boton(cut, "button", "Pedir prioridad de validación").ClickAsync(new MouseEventArgs());
                break;
            case "documentacion":
                await cut.Find(".timeline-adjunto-actualizar-documento").ClickAsync(new MouseEventArgs());
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(componente), componente, "Vía sin acción en esta prueba.");
        }
    }

    private static async Task PulsarEnElMenuDelAdjuntoAsync(IRenderedComponent<Bandeja> cut, string accion)
    {
        await cut.Find("button[aria-label='Más acciones de seguro.pdf']").ClickAsync(new MouseEventArgs());
        await cut.FindAll(".adjb-m button").Single(b => b.TextContent.Trim() == accion).ClickAsync(new MouseEventArgs());
    }
}
