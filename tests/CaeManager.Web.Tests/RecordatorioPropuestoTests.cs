using Bunit;
using CaeManager.Application.Comunicaciones.Commands.AprobarRecordatorioConversacion;
using CaeManager.Application.Comunicaciones.Commands.DescartarRecordatorioConversacion;
using CaeManager.Application.Comunicaciones.Commands.RestaurarRecordatorioConversacion;
using CaeManager.Application.Comunicaciones.Queries.ObtenerRecordatorioPropuestoConversacion;
using CaeManager.Application.Integraciones;
using CaeManager.Domain.Common;
using CaeManager.Domain.Comunicaciones;
using CaeManager.Web.Components.DesignSystem;
using CaeManager.Web.Features.Comunicaciones.Components;
using FluentAssertions;
using MediatR;
using Microsoft.Extensions.DependencyInjection;

namespace CaeManager.Web.Tests;

/// <summary>
/// El recordatorio propuesto a los dos días laborables de espera de respuesta externa (maqueta Flujos 13, «Recordatorio
/// propuesto»): una fila «Propuesto» con «Revisar» que abre el drawer con Para, Motivo, Asunto y el texto editable; nada sale
/// hasta «Aprobar y enviar», el error se ve dentro del drawer y «Descartar» se puede deshacer desde el aviso.
/// </summary>
public class RecordatorioPropuestoTests : BunitContext
{
    private readonly MediatorDeRecordatorio _mediator = new();
    private readonly Guid _conversacionId = Guid.NewGuid();
    private readonly Guid _versionPintada = Guid.NewGuid();
    private int _relecturasPedidas;
    private ToastService Toasts => Services.GetRequiredService<ToastService>();

    public RecordatorioPropuestoTests()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        Services.AddLogging().AddLocalization();
        Services.AddScoped<IMediator>(_ => _mediator);
        Services.AddScoped<ToastService>();
    }

    private IRenderedComponent<RecordatorioPropuesto> Renderizar(Action? alEnviar = null) =>
        Render<RecordatorioPropuesto>(p => p
            .Add(c => c.ConversacionId, _conversacionId)
            .Add(c => c.Asunto, "Documentación de octubre")
            .Add(c => c.Estado, EstadoConversacion.EsperandoRespuestaExterna)
            .Add(c => c.Version, _versionPintada)
            .Add(c => c.OnConversacionDesfasada, () => { _relecturasPedidas++; _alPedirRelectura?.Invoke(); })
            .Add(c => c.OnEnviado, () => alEnviar?.Invoke()));

    private Action? _alPedirRelectura;

    /// <summary>La página ha vuelto a leer el hilo y pinta la versión de la que habla la propuesta de ahora.</summary>
    private void VerVersionActual(IRenderedComponent<RecordatorioPropuesto> componente) =>
        componente.Render(p => p.Add(c => c.Version, _mediator.Propuesta!.VersionConversacion));

    private RecordatorioPropuestoDto Proponer()
    {
        _mediator.Propuesta = new RecordatorioPropuestoDto(
            Guid.NewGuid(), new DateTime(2026, 10, 16, 8, 0, 0, DateTimeKind.Utc), new DateTime(2026, 10, 20, 5, 0, 0, DateTimeKind.Utc),
            _versionPintada, "cae@mnorte.example");
        return _mediator.Propuesta;
    }

    private static void Revisar(IRenderedComponent<RecordatorioPropuesto> componente) =>
        componente.FindAll("button").Single(b => b.TextContent.Trim() == "Revisar").Click();

    /// <summary>El campo no repinta lo tecleado: en el DOM sigue el texto con el que se pintó.</summary>
    private static string Borrador(IRenderedComponent<RecordatorioPropuesto> componente) =>
        componente.FindComponent<CampoTextarea>().Instance.Valor;

    private static void Pulsar(IRenderedComponent<RecordatorioPropuesto> componente, string texto) =>
        componente.FindAll(".drawer-pie button").Single(b => b.TextContent.Trim() == texto).Click();

    [Fact]
    public void Sin_propuesta_no_pinta_nada()
    {
        var componente = Renderizar();

        componente.FindAll(".recordatorio-propuesto").Should().BeEmpty();
        componente.FindAll(".drawer-pie").Should().BeEmpty("sin propuesta no hay drawer que abrir");
        _mediator.Enviados.Should().BeEmpty("sin propuesta no se aprueba ni se descarta nada");
    }

    [Fact]
    public void Con_propuesta_pinta_la_fila_Propuesto_y_no_envia_nada_hasta_aprobar()
    {
        Proponer();

        var componente = Renderizar();

        var fila = componente.Find(".recordatorio-propuesto");
        fila.TextContent.Should().Contain("Recordatorio · Documentación de octubre").And.Contain("Propuesto")
            .And.Contain("A cae@mnorte.example").And.Contain("16/10/2026");
        componente.FindAll(".drawer-pie").Should().BeEmpty("el drawer se abre con «Revisar»");
        _mediator.Enviados.Should().BeEmpty("nada se envía solo");
    }

    [Fact]
    public void Revisar_abre_el_drawer_con_Para_Motivo_Asunto_el_borrador_y_el_aviso()
    {
        Proponer();
        var componente = Renderizar();

        Revisar(componente);

        componente.Markup.Should().Contain("Propuesto por TALVEG el 20/10/2026 a las 07:00", "hora peninsular, no la del servidor");
        componente.Markup.Should().Contain("cae@mnorte.example").And.Contain("Sin respuesta desde el 16/10/2026")
            .And.Contain("RE: Documentación de octubre");
        Borrador(componente).Should().Contain("Documentación de octubre");
        componente.Find(".recordatorio-propuesto-aviso").TextContent.Should().Be("Al aprobar se envía. No se puede deshacer.");
        componente.FindAll(".drawer-pie button").Select(b => b.TextContent.Trim()).Should()
            .Equal(["Descartar", "Cancelar", "Aprobar y enviar"], "maqueta: Descartar a la izquierda, lejos de la primaria");
        _mediator.Enviados.Should().BeEmpty();
    }

    [Fact]
    public void Aprobar_envia_el_texto_editado_cierra_y_avisa_con_el_destinatario()
    {
        var propuesta = Proponer();
        var avisada = false;
        var componente = Renderizar(() => avisada = true);
        Revisar(componente);

        componente.Find("textarea").Input("Hola, ¿pudisteis revisarlo?");
        Pulsar(componente, "Aprobar y enviar");

        var aprobacion = _mediator.Enviados.OfType<AprobarRecordatorioConversacionCommand>().Should().ContainSingle().Subject;
        aprobacion.ConversacionId.Should().Be(_conversacionId);
        aprobacion.PropuestaId.Should().Be(propuesta.PropuestaId);
        aprobacion.CuerpoHtml.Should().Be("Hola, ¿pudisteis revisarlo?");
        aprobacion.VersionVista.Should().Be(propuesta.VersionConversacion, "solo sale si la conversación sigue como se veía");
        avisada.Should().BeTrue("la página recarga el hilo con el recordatorio ya enviado");
        componente.FindAll(".recordatorio-propuesto").Should().BeEmpty();
        componente.FindAll(".drawer-pie").Should().BeEmpty();
        Toasts.Mensajes.Should().ContainSingle(t => t.Mensaje == "Recordatorio enviado a cae@mnorte.example." && t.TextoAccion == null,
            "lo enviado no tiene Deshacer");
    }

    [Fact]
    public void Enviado_el_recordatorio_una_recarga_que_falla_avisa_de_la_carga_y_no_del_envio()
    {
        Proponer();
        var componente = Renderizar(() => throw new InvalidOperationException("La recarga falla."));
        Revisar(componente);

        Pulsar(componente, "Aprobar y enviar");

        Toasts.Mensajes.Select(t => t.Mensaje).Should().Equal(
            "Recordatorio enviado a cae@mnorte.example.", "No se han podido cargar los últimos cambios.");
        componente.FindAll(".recordatorio-propuesto").Should().BeEmpty("no queda nada que volver a aprobar");
        componente.Markup.Should().NotContain("No se ha enviado");
        _mediator.Enviados.OfType<AprobarRecordatorioConversacionCommand>().Should().ContainSingle();
    }

    [Fact]
    public void Si_el_envio_falla_el_error_se_ve_en_el_drawer_y_la_propuesta_sigue()
    {
        Proponer();
        _mediator.ResultadoAprobar = Result.Fallo(Error.Crear("Conversacion.ConexionNoDisponible", "El buzón no está disponible."));
        var componente = Renderizar();
        Revisar(componente);

        Pulsar(componente, "Aprobar y enviar");

        componente.Markup.Should().Contain("No se ha enviado. El recordatorio sigue propuesto.").And.Contain("El buzón no está disponible.");
        componente.FindAll(".drawer-pie").Should().NotBeEmpty("sigue abierto para reintentar");
        componente.FindAll(".recordatorio-propuesto").Should().NotBeEmpty();
    }

    [Fact]
    public void Si_el_correo_pide_otra_direccion_se_avisa_y_solo_sale_a_quien_se_ve_tras_confirmarlo()
    {
        Proponer();
        _mediator.ResultadoAprobar = Result.Fallo(DireccionesDeRespuesta.PideOtraDireccion);
        var componente = Renderizar();
        Revisar(componente);

        Pulsar(componente, "Aprobar y enviar");
        Pulsar(componente, "Aprobar y enviar");

        _mediator.Enviados.OfType<AprobarRecordatorioConversacionCommand>().Should().ContainSingle("falta confirmar")
            .Which.OtraDireccionVista.Should().BeFalse();
        componente.Markup.Should().Contain("Este correo pide que se le responda en otra dirección").And.Contain("irá a cae@mnorte.example");

        _mediator.ResultadoAprobar = Result.Exito();
        componente.FindAll("button").Single(b => b.TextContent.Trim() == "Confirmar destinatario").Click();
        Pulsar(componente, "Aprobar y enviar");

        _mediator.Enviados.OfType<AprobarRecordatorioConversacionCommand>().Last().OtraDireccionVista.Should().BeTrue();
        Toasts.Mensajes.Should().Contain(t => t.Mensaje == "Recordatorio enviado a cae@mnorte.example.");
    }

    [Fact]
    public void Si_no_se_sabe_si_salio_se_avisa_y_no_se_ofrece_enviarlo_otra_vez()
    {
        Proponer();
        _mediator.ResultadoAprobar = Result.Fallo(EnvioIncierto.Correo);
        var recargas = 0;
        var componente = Renderizar(alEnviar: () => recargas++);
        Revisar(componente);

        Pulsar(componente, "Aprobar y enviar");

        Toasts.Mensajes.Should().ContainSingle(t =>
            t.Mensaje == "No sabemos si el recordatorio salió. Compruébalo en Enviados de Outlook antes de volver a escribir.");
        componente.Markup.Should().NotContain("No se ha enviado");
        componente.FindAll(".recordatorio-propuesto").Should().BeEmpty("no queda nada que volver a aprobar");
        recargas.Should().Be(1, "la lista de la página dejaría de ofrecerlo solo al refrescarse");
        componente.FindAll(".drawer-pie").Should().BeEmpty();
    }

    /// <summary>
    /// Entró un correo de otro interlocutor: el rechazo relee la propuesta y el drawer sigue abierto con el texto escrito, pero para
    /// aprobar otra vez hay que confirmar el destinatario nuevo, que ya se ve.
    /// </summary>
    [Fact]
    public void Si_el_destinatario_cambio_no_se_envia_se_ve_el_nuevo_y_el_texto_escrito_sigue()
    {
        var vista = Proponer();
        var actual = vista with { VersionConversacion = Guid.NewGuid(), Destinatario = "otro@mnorte.example" };
        _mediator.ResultadoAprobar = ConversacionCambiada;
        _mediator.AlAprobar = () => _mediator.Propuesta = actual;
        var avisada = false;
        var componente = Renderizar(() => avisada = true);
        Revisar(componente);
        componente.Find("textarea").Input("Texto mío");

        Pulsar(componente, "Aprobar y enviar");

        avisada.Should().BeFalse("no ha salido nada");
        componente.Find(".recordatorio-propuesto").TextContent.Should().Contain("A otro@mnorte.example").And.NotContain("cae@mnorte.example");
        componente.Find(".rejilla-datos").TextContent.Should().Contain("otro@mnorte.example").And.NotContain("cae@mnorte.example");
        componente.Markup.Should().Contain("La conversación ha cambiado y el mensaje no ha salido.");
        Borrador(componente).Should().Be("Texto mío");
        ExigeActualizar(componente);
        VerVersionActual(componente);
        ExigeConfirmar(componente, "Ahora el recordatorio saldrá para otro@mnorte.example.");

        _mediator.ResultadoAprobar = Result.Exito();
        _mediator.AlAprobar = null;
        ConfirmarDestinatario(componente);
        Pulsar(componente, "Aprobar y enviar");

        _mediator.Enviados.OfType<AprobarRecordatorioConversacionCommand>().Select(a => (a.VersionVista, a.CuerpoHtml)).Should()
            .Equal((vista.VersionConversacion, "Texto mío"), (actual.VersionConversacion, "Texto mío"));
    }

    [Fact]
    public void Si_la_conversacion_cambio_con_el_mismo_destinatario_se_puede_reintentar_en_el_drawer()
    {
        var vista = Proponer();
        var actual = vista with { VersionConversacion = Guid.NewGuid() };
        _mediator.ResultadoAprobar = ConversacionCambiada;
        _mediator.AlAprobar = () => _mediator.Propuesta = actual;
        var componente = Renderizar();
        Revisar(componente);
        componente.Find("textarea").Input("Texto mío");

        Pulsar(componente, "Aprobar y enviar");

        componente.Markup.Should().Contain("La conversación ha cambiado y el mensaje no ha salido.");
        Borrador(componente).Should().Be("Texto mío");
        ExigeActualizar(componente);
        _relecturasPedidas.Should().Be(1, "se pide a la página el mensaje que ha cambiado la conversación");
        VerVersionActual(componente);
        ExigeConfirmar(componente, "Ahora el recordatorio saldrá para cae@mnorte.example.");

        ConfirmarDestinatario(componente);
        Pulsar(componente, "Aprobar y enviar");

        _mediator.Enviados.OfType<AprobarRecordatorioConversacionCommand>().Select(a => a.VersionVista).Should()
            .Equal(vista.VersionConversacion, actual.VersionConversacion);
    }

    /// <summary>La página recarga el hilo con el drawer abierto: el destinatario no cambia bajo el clic de «Aprobar y enviar».</summary>
    [Fact]
    public void Si_al_recargar_el_hilo_cambia_el_destinatario_hay_que_confirmarlo_y_el_texto_escrito_sigue()
    {
        var vista = Proponer();
        var componente = Renderizar();
        Revisar(componente);
        componente.Find("textarea").Input("Texto mío");

        _mediator.Propuesta = vista with { VersionConversacion = Guid.NewGuid(), Destinatario = "otro@mnorte.example" };
        // El correo entró con retraso: ni el estado ni la fecha del último mensaje cambian, solo la versión.
        VerVersionActual(componente);

        Borrador(componente).Should().Be("Texto mío");
        ExigeConfirmar(componente, "Ahora el recordatorio saldrá para otro@mnorte.example.");
        _mediator.Enviados.Should().BeEmpty();
        componente.FindComponent<DrawerFormulario>().Instance.HayCambios().Should().BeTrue("salir de la pantalla pregunta antes de perder el texto");
    }

    /// <summary>El clic se hizo viendo el segundo destinatario, pero llega cuando ya se ve el tercero.</summary>
    [Fact]
    public async Task Confirmar_un_destinatario_que_ya_no_es_el_que_se_ve_no_confirma_el_nuevo()
    {
        var vista = Proponer();
        var componente = Renderizar();
        Revisar(componente);
        _mediator.Propuesta = vista with { VersionConversacion = Guid.NewGuid(), Destinatario = "segundo@mnorte.example" };
        VerVersionActual(componente);
        var botonDelSegundo = BotonDeConfirmar(componente);
        var clicEnCamino = botonDelSegundo.OnClick;
        _mediator.Propuesta = vista with { VersionConversacion = Guid.NewGuid(), Destinatario = "tercero@mnorte.example" };
        VerVersionActual(componente);

        await componente.InvokeAsync(() => clicEnCamino.InvokeAsync());

        ExigeConfirmar(componente, "Ahora el recordatorio saldrá para tercero@mnorte.example.");
        BotonDeConfirmar(componente).Should().NotBeSameAs(botonDelSegundo, "un botón reutilizado entregaría el clic con la confirmación nueva");
        ConfirmarDestinatario(componente);
        componente.FindAll(".recordatorio-propuesto-cambio").Should().BeEmpty();
    }

    /// <summary>Dos clics seguidos en «Revisar»: el segundo llega con el drawer abierto y el destinatario ya cambiado.</summary>
    [Fact]
    public async Task Un_segundo_clic_en_Revisar_no_confirma_el_destinatario_nuevo()
    {
        var vista = Proponer();
        var componente = Renderizar();
        var clicEnCamino = componente.FindComponents<Boton>().Single(b => b.Markup.Contains("Revisar")).Instance.OnClick;
        Revisar(componente);
        _mediator.Propuesta = vista with { VersionConversacion = Guid.NewGuid(), Destinatario = "otro@mnorte.example" };
        VerVersionActual(componente);

        await componente.InvokeAsync(() => clicEnCamino.InvokeAsync());

        ExigeConfirmar(componente, "Ahora el recordatorio saldrá para otro@mnorte.example.");
    }

    /// <summary>Lo escrito para una propuesta y descartado al cerrar no reaparece al revisar la siguiente.</summary>
    [Fact]
    public async Task Lo_descartado_al_cerrar_no_vuelve_al_revisar_otra_propuesta()
    {
        var primera = Proponer();
        var componente = Renderizar();
        Revisar(componente);
        var porDefecto = Borrador(componente);
        componente.Find("textarea").Input("Texto mío");
        _mediator.Propuesta = primera with { PropuestaId = Guid.NewGuid(), VersionConversacion = Guid.NewGuid() };
        VerVersionActual(componente);
        Borrador(componente).Should().Be("Texto mío", "control: con el drawer abierto se conserva");

        await componente.InvokeAsync(() => componente.FindComponent<DrawerFormulario>().Instance.VisibleChanged.InvokeAsync(false));
        Revisar(componente);

        Borrador(componente).Should().Be(porDefecto);
    }

    /// <summary>Otra sesión lo está enviando: la propuesta no consta, y vuelve porque el envío falla.</summary>
    [Fact]
    public void Si_la_propuesta_deja_de_constar_un_momento_el_drawer_y_el_texto_siguen()
    {
        var vista = Proponer();
        var componente = Renderizar();
        Revisar(componente);
        componente.Find("textarea").Input("Texto mío");
        var version = Guid.NewGuid();

        _mediator.Propuesta = null;
        componente.Render(p => p.Add(c => c.Version, version));
        Borrador(componente).Should().Be("Texto mío");
        ExigeActualizar(componente);
        Actualizar(componente);
        componente.Markup.Should().Contain("El recordatorio ya no está propuesto");
        Borrador(componente).Should().Be("Texto mío", "aún se está enviando en la otra sesión");

        _mediator.Propuesta = vista with { VersionConversacion = version };
        Actualizar(componente);
        ExigeConfirmar(componente, "Ahora el recordatorio saldrá para cae@mnorte.example.");
        ConfirmarDestinatario(componente);
        Pulsar(componente, "Aprobar y enviar");

        _mediator.Enviados.OfType<AprobarRecordatorioConversacionCommand>().Should().ContainSingle()
            .Which.Should().Match<AprobarRecordatorioConversacionCommand>(c => c.CuerpoHtml == "Texto mío" && c.VersionVista == version);
    }

    /// <summary>La conversación cambió entre que la página la leyó y se preguntó por la propuesta: el mensaje nuevo no se ha visto.</summary>
    [Fact]
    public void Con_la_propuesta_de_una_version_sin_pintar_no_se_aprueba_hasta_ver_la_conversacion()
    {
        var actual = Proponer() with { VersionConversacion = Guid.NewGuid() };
        _mediator.Propuesta = actual;
        var componente = Renderizar();

        Revisar(componente);

        ExigeActualizar(componente);
        _relecturasPedidas.Should().Be(1);
        _alPedirRelectura = () => VerVersionActual(componente);
        Actualizar(componente);
        ExigeConfirmar(componente, "Ahora el recordatorio saldrá para cae@mnorte.example.");
        ConfirmarDestinatario(componente);
        Pulsar(componente, "Aprobar y enviar");

        _mediator.Enviados.OfType<AprobarRecordatorioConversacionCommand>().Should().ContainSingle().Which.VersionVista.Should().Be(actual.VersionConversacion);
    }

    /// <summary>Con el drawer cerrado, otra sesión lo reserva y su envío falla: la propuesta vuelve sin que la conversación cambie otra vez.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Si_la_propuesta_deja_de_constar_con_el_drawer_cerrado_Revisar_vuelve_a_preguntar(bool vuelve)
    {
        var vista = Proponer();
        var componente = Renderizar();
        var version = Guid.NewGuid();
        _mediator.Propuesta = null;
        componente.Render(p => p.Add(c => c.Version, version));
        componente.FindAll(".recordatorio-propuesto").Should().NotBeEmpty();
        if (vuelve) _mediator.Propuesta = vista with { VersionConversacion = version };

        Revisar(componente);

        if (vuelve)
        {
            Pulsar(componente, "Aprobar y enviar");
            _mediator.Enviados.OfType<AprobarRecordatorioConversacionCommand>().Should().ContainSingle().Which.VersionVista.Should().Be(version);
            return;
        }

        componente.FindAll(".recordatorio-propuesto").Should().BeEmpty();
        componente.FindAll(".drawer-pie").Should().BeEmpty();
        Toasts.Mensajes.Should().ContainSingle(t => t.Mensaje == "El recordatorio ya no está propuesto: la conversación ha cambiado.");
    }

    /// <summary>La espera terminó y empezó otra: el texto se escribió para la anterior y no sale sin que se confirme.</summary>
    [Fact]
    public void Si_al_fallar_la_aprobacion_la_propuesta_ya_es_otra_no_sale_sin_confirmar()
    {
        var primera = Proponer();
        var segunda = primera with { PropuestaId = Guid.NewGuid(), VersionConversacion = Guid.NewGuid() };
        _mediator.ResultadoAprobar = ConversacionCambiada;
        _mediator.AlAprobar = () => _mediator.Propuesta = segunda;
        var componente = Renderizar();
        Revisar(componente);
        componente.Find("textarea").Input("Texto mío");

        Pulsar(componente, "Aprobar y enviar");

        VerVersionActual(componente);
        ExigeConfirmar(componente, "Ahora el recordatorio saldrá para cae@mnorte.example.");
        Borrador(componente).Should().Be("Texto mío");
        componente.FindComponent<DrawerFormulario>().Instance.HayCambios().Should().BeTrue("lo escrito no pasa a ser el texto de partida");
        _mediator.Enviados.OfType<AprobarRecordatorioConversacionCommand>().Should().ContainSingle()
            .Which.PropuestaId.Should().Be(primera.PropuestaId);
    }

    /// <summary>El rechazo llega cuando la fila ya enseña otra conversación: se avisa, sin tocar la propuesta de esta.</summary>
    [Fact]
    public async Task Un_rechazo_que_llega_con_otra_conversacion_abierta_se_avisa_y_no_toca_la_suya()
    {
        Proponer();
        var envio = new TaskCompletionSource<Result>();
        _mediator.EnvioPendiente = envio;
        var componente = Renderizar();
        Revisar(componente);
        componente.Find("textarea").Input("Texto de la primera");
        Pulsar(componente, "Aprobar y enviar");
        Proponer();
        componente.Render(p => p.Add(c => c.ConversacionId, Guid.NewGuid()));
        Revisar(componente);

        await componente.InvokeAsync(() => envio.SetResult(ConversacionCambiada));

        componente.WaitForAssertion(() => Toasts.Mensajes.Should().ContainSingle(t => t.Mensaje.Contains("La conversación ha cambiado y el mensaje no ha salido.")));
        Borrador(componente).Should().NotContain("Texto de la primera");
        componente.Markup.Should().NotContain("No se ha enviado.");
    }

    /// <summary>El envío de una conversación falla cuando la fila ya enseña otra: el error no se pinta en el formulario de esta.</summary>
    [Fact]
    public async Task Un_error_que_llega_con_otra_conversacion_abierta_se_avisa_fuera_de_su_formulario()
    {
        Proponer();
        var envio = new TaskCompletionSource<Result>();
        _mediator.EnvioPendiente = envio;
        var componente = Renderizar();
        Revisar(componente);
        Pulsar(componente, "Aprobar y enviar");
        Proponer();
        componente.Render(p => p.Add(c => c.ConversacionId, Guid.NewGuid()));
        Revisar(componente);

        await componente.InvokeAsync(() => envio.SetException(new InvalidOperationException("boom")));

        componente.WaitForAssertion(() => Toasts.Mensajes.Should().ContainSingle(t => t.Tono == TonoToast.Error));
        componente.FindComponent<DrawerFormulario>().Instance.MensajeError.Should().BeNullOrEmpty();
    }

    private int _avisosDeTexto;

    /// <summary>El recordatorio con el borrador de la página, como lo pinta la Bandeja.</summary>
    private (IRenderedComponent<RecordatorioPropuesto> Componente, BorradorDeRecordatorio Escrito) RenderizarConBorradorDeLaPagina(string? texto = null)
    {
        var escrito = new BorradorDeRecordatorio(() => _avisosDeTexto++);
        if (texto is not null) escrito.Guardar(_conversacionId, texto);
        return (Montar(escrito), escrito);
    }

    private IRenderedComponent<RecordatorioPropuesto> Montar(BorradorDeRecordatorio escrito) =>
        Render<RecordatorioPropuesto>(p => p
            .Add(c => c.ConversacionId, _conversacionId)
            .Add(c => c.Asunto, "Documentación de octubre")
            .Add(c => c.Estado, EstadoConversacion.EsperandoRespuestaExterna)
            .Add(c => c.Version, _versionPintada)
            .Add(c => c.BorradorDeLaPagina, escrito));

    /// <summary>
    /// Dos consultas iniciales a la vez (otra lectura del hilo cambia la versión antes de la primera respuesta). Llegue antes una u otra,
    /// solo cuenta la última, y lo escrito antes de retirarse el formulario vuelve con ella.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Con_dos_consultas_a_la_vez_solo_cuenta_la_ultima_y_lo_escrito_no_se_pierde(bool primeroLaAnterior)
    {
        var propuesta = Proponer();
        var anterior = new TaskCompletionSource<RecordatorioPropuestoDto?>();
        var ultima = new TaskCompletionSource<RecordatorioPropuestoDto?>();
        _mediator.AlConsultar = () => anterior.Task;
        var (componente, escrito) = RenderizarConBorradorDeLaPagina("Texto mío");
        _mediator.AlConsultar = () => ultima.Task;
        var nueva = propuesta with { VersionConversacion = Guid.NewGuid() };
        componente.Render(p => p.Add(c => c.Version, nueva.VersionConversacion));

        if (primeroLaAnterior) await componente.InvokeAsync(() => anterior.SetResult(null));
        await componente.InvokeAsync(() => ultima.SetResult(nueva));
        if (!primeroLaAnterior) await componente.InvokeAsync(() => anterior.SetResult(null));

        componente.WaitForAssertion(() => Borrador(componente).Should().Be("Texto mío"));
        escrito.Texto(_conversacionId).Should().Be("Texto mío");
        Toasts.Mensajes.Should().BeEmpty();
        _mediator.Consultas.Should().Be(2);
    }

    /// <summary>Repintar la página con la misma conversación no repite la consulta que está en curso.</summary>
    [Fact]
    public void Un_repintado_con_la_consulta_en_curso_no_la_repite()
    {
        _mediator.AlConsultar = () => new TaskCompletionSource<RecordatorioPropuestoDto?>().Task;
        var componente = Renderizar();

        componente.Render(p => p.Add(c => c.Asunto, "Otro asunto"));

        _mediator.Consultas.Should().Be(1);
    }

    /// <summary>
    /// La consulta falla al volver a montar el formulario: el fallo se queda aquí, sin llevarse la página, y reintentar recupera lo escrito.
    /// </summary>
    [Fact]
    public void Si_falla_la_consulta_se_puede_reintentar_y_lo_escrito_sigue()
    {
        Proponer();
        _mediator.AlConsultar = () => Task.FromException<RecordatorioPropuestoDto?>(new InvalidOperationException("boom"));
        var (componente, escrito) = RenderizarConBorradorDeLaPagina("Texto mío");

        componente.Find("[role=alert]").TextContent.Should().Contain("No se han podido cargar los últimos cambios.");
        componente.FindAll("section.recordatorio-propuesto").Should().BeEmpty();
        escrito.HayTexto.Should().BeTrue();
        componente.Render(p => p.Add(c => c.Asunto, "Otro asunto"));
        _mediator.Consultas.Should().Be(1, "una consulta fallida no se repite con cada repintado");

        _mediator.AlConsultar = null;
        componente.FindAll("button").Single(b => b.TextContent.Trim() == "Reintentar").Click();

        componente.FindAll("button").Should().NotContain(b => b.TextContent.Trim() == "Reintentar");
        Borrador(componente).Should().Be("Texto mío");
        ExigeConfirmar(componente, "Ahora el recordatorio saldrá para cae@mnorte.example.");
    }

    /// <summary>La página se entera al empezar y al terminar de haber texto, no con cada tecla.</summary>
    [Fact]
    public void El_borrador_de_la_pagina_sigue_a_lo_escrito_y_avisa_solo_al_empezar_y_al_terminar()
    {
        Proponer();
        var (componente, escrito) = RenderizarConBorradorDeLaPagina();
        Revisar(componente);
        var inicial = Borrador(componente);
        escrito.HayTexto.Should().BeFalse("abrir no es escribir");

        componente.Find("textarea").Input("Texto");
        componente.Find("textarea").Input("Texto mío");
        escrito.Texto(_conversacionId).Should().Be("Texto mío");
        _avisosDeTexto.Should().Be(1);

        componente.Find("textarea").Input(inicial);
        escrito.HayTexto.Should().BeFalse("vuelve a ser el texto de partida");
        _avisosDeTexto.Should().Be(2);
    }

    /// <summary>Enviado o descartado con el formulario ya retirado, lo escrito ya no está a medias.</summary>
    [Theory]
    [InlineData("Aprobar y enviar")]
    [InlineData("Descartar")]
    public async Task Lo_resuelto_con_el_formulario_retirado_borra_lo_escrito(string accion)
    {
        Proponer();
        var respuesta = new TaskCompletionSource<Result>();
        _mediator.EnvioPendiente = _mediator.DescartePendiente = respuesta;
        var (componente, escrito) = RenderizarConBorradorDeLaPagina();
        Revisar(componente);
        componente.Find("textarea").Input("Texto mío");
        Pulsar(componente, accion);

        await componente.InvokeAsync(componente.Instance.Dispose);
        escrito.HayTexto.Should().BeTrue("control: aún no ha respondido");
        await componente.InvokeAsync(() => respuesta.SetResult(Result.Exito()));

        componente.WaitForAssertion(() => escrito.HayTexto.Should().BeFalse());
    }

    /// <summary>
    /// Mientras se envía o se descarta desde aquí la propuesta no consta. Si otra lectura del hilo lo ve, ni se cierra ni se suelta lo
    /// escrito: la acción puede fallar.
    /// </summary>
    [Theory]
    [InlineData("Aprobar y enviar")]
    [InlineData("Descartar")]
    public async Task Una_consulta_vacia_durante_la_accion_propia_no_suelta_lo_escrito(string accion)
    {
        var vista = Proponer();
        var respuesta = new TaskCompletionSource<Result>();
        _mediator.EnvioPendiente = _mediator.DescartePendiente = respuesta;
        var (componente, escrito) = RenderizarConBorradorDeLaPagina();
        Revisar(componente);
        componente.Find("textarea").Input("Texto mío");
        Pulsar(componente, accion);
        var version = Guid.NewGuid();
        _mediator.Propuesta = null;

        componente.Render(p => p.Add(c => c.Version, version).Add(c => c.FechaUltimoMensajeUtc, new DateTime(2026, 10, 19, 8, 0, 0, DateTimeKind.Utc)));

        _mediator.Consultas.Should().Be(2, "control: el cambio del hilo sí se ha consultado");
        escrito.Texto(_conversacionId).Should().Be("Texto mío");
        Toasts.Mensajes.Should().BeEmpty();

        _mediator.Propuesta = vista with { VersionConversacion = version };
        await componente.InvokeAsync(() => respuesta.SetResult(ConversacionCambiada));

        componente.WaitForAssertion(() => ExigeConfirmar(componente, "Ahora el recordatorio saldrá para cae@mnorte.example."));
        Borrador(componente).Should().Be("Texto mío");
    }

    /// <summary>Otra lectura del hilo carga la propuesta restaurada antes que «Deshacer»: el texto editado vuelve igualmente.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Deshacer_devuelve_el_texto_aunque_otra_lectura_se_adelante(bool yaAbierto)
    {
        var vista = Proponer();
        var componente = Renderizar();
        var version = Guid.NewGuid();
        // Va puesto antes de descartar: «Deshacer» avisa a la página con el aviso de entonces.
        componente.Render(p => p.Add(c => c.OnDescartadoORestaurado, () =>
        {
            if (!_mediator.Enviados.OfType<RestaurarRecordatorioConversacionCommand>().Any()) return;
            _mediator.Propuesta = vista with { VersionConversacion = version };
            componente.Render(q => q.Add(c => c.Version, version));
            if (yaAbierto) Revisar(componente);
        }));
        Revisar(componente);
        componente.Find("textarea").Input("Texto mío");
        Pulsar(componente, "Descartar");

        await componente.InvokeAsync(() => Toasts.Mensajes.Single(t => t.Mensaje == "Recordatorio descartado.").OnAccion!());

        if (yaAbierto) ExigeConfirmar(componente, "Ahora el recordatorio saldrá para cae@mnorte.example.");
        else
        {
            Revisar(componente);
            componente.WaitForElement("textarea");
        }
        Borrador(componente).Should().Be("Texto mío");
    }

    /// <summary>Lo que se escribe en la propuesta restaurada antes de que «Deshacer» acabe se queda, también si otra sesión la está enviando.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Deshacer_no_toca_lo_escrito_despues_en_la_propuesta_restaurada(bool siguePropuesta)
    {
        var vista = Proponer();
        var (componente, escrito) = RenderizarConBorradorDeLaPagina();
        var version = Guid.NewGuid();
        componente.Render(p => p.Add(c => c.OnDescartadoORestaurado, () =>
        {
            if (!_mediator.Enviados.OfType<RestaurarRecordatorioConversacionCommand>().Any()) return;
            _mediator.Propuesta = vista with { VersionConversacion = version };
            componente.Render(q => q.Add(c => c.Version, version));
            Revisar(componente);
            componente.Find("textarea").Input("Texto nuevo");
            if (!siguePropuesta) _mediator.Propuesta = null;
        }));
        Revisar(componente);
        componente.Find("textarea").Input("Texto mío");
        Pulsar(componente, "Descartar");

        await componente.InvokeAsync(() => Toasts.Mensajes.Single(t => t.Mensaje == "Recordatorio descartado.").OnAccion!());

        Borrador(componente).Should().Be("Texto nuevo");
        escrito.Texto(_conversacionId).Should().Be("Texto nuevo");
    }

    /// <summary>El texto era para la propuesta descartada: si al deshacer consta otra, esa empieza con el texto de partida.</summary>
    [Fact]
    public async Task Deshacer_no_pasa_el_texto_a_otra_propuesta()
    {
        var vista = Proponer();
        var componente = Renderizar();
        componente.Render(p => p.Add(c => c.OnDescartadoORestaurado, () =>
        {
            if (_mediator.Enviados.OfType<RestaurarRecordatorioConversacionCommand>().Any())
                _mediator.Propuesta = vista with { PropuestaId = Guid.NewGuid() };
        }));
        Revisar(componente);
        var inicial = Borrador(componente);
        componente.Find("textarea").Input("Texto mío");
        Pulsar(componente, "Descartar");

        await componente.InvokeAsync(() => Toasts.Mensajes.Single(t => t.Mensaje == "Recordatorio descartado.").OnAccion!());

        Revisar(componente);
        Borrador(componente).Should().Be(inicial);
    }

    /// <summary>Un envío que falla con el formulario retirado deja lo escrito para el que se monte después.</summary>
    [Fact]
    public async Task Un_envio_fallido_con_el_formulario_retirado_conserva_lo_escrito()
    {
        Proponer();
        var respuesta = new TaskCompletionSource<Result>();
        _mediator.EnvioPendiente = respuesta;
        var (componente, escrito) = RenderizarConBorradorDeLaPagina();
        Revisar(componente);
        componente.Find("textarea").Input("Texto mío");
        Pulsar(componente, "Aprobar y enviar");
        await componente.InvokeAsync(componente.Instance.Dispose);

        await componente.InvokeAsync(() => respuesta.SetResult(ConversacionCambiada));

        componente.WaitForAssertion(() => Toasts.Mensajes.Should().ContainSingle());
        Borrador(Montar(escrito)).Should().Be("Texto mío");
    }

    /// <summary>Retirado con la consulta en curso, su respuesta no toca lo escrito, que es para el que se monte después.</summary>
    [Fact]
    public async Task Una_respuesta_que_llega_al_formulario_retirado_no_toca_lo_escrito()
    {
        var consulta = new TaskCompletionSource<RecordatorioPropuestoDto?>();
        _mediator.AlConsultar = () => consulta.Task;
        var (componente, escrito) = RenderizarConBorradorDeLaPagina("Texto mío");
        await componente.InvokeAsync(componente.Instance.Dispose);

        await componente.InvokeAsync(() => consulta.SetResult(null));

        escrito.Texto(_conversacionId).Should().Be("Texto mío");
        Toasts.Mensajes.Should().BeEmpty();
    }

    /// <summary>Al volver ya no hay recordatorio que aprobar: se dice que lo escrito no se conserva, y la página deja de preguntar por ello.</summary>
    [Fact]
    public void Lo_escrito_de_un_recordatorio_que_ya_no_esta_propuesto_se_suelta_diciendolo()
    {
        var (_, escrito) = RenderizarConBorradorDeLaPagina("Texto mío");

        escrito.HayTexto.Should().BeFalse();
        Toasts.Mensajes.Should().ContainSingle(t => t.Mensaje.Contains("lo que habías escrito no se ha conservado"));
    }

    /// <summary>Cerrar aceptando perder los cambios también los borra de la página.</summary>
    [Fact]
    public async Task Cerrar_el_formulario_aceptando_el_descarte_borra_lo_escrito()
    {
        Proponer();
        var (componente, escrito) = RenderizarConBorradorDeLaPagina();
        Revisar(componente);
        componente.Find("textarea").Input("Texto mío");

        await componente.InvokeAsync(() => componente.FindComponent<DrawerFormulario>().Instance.VisibleChanged.InvokeAsync(false));

        escrito.HayTexto.Should().BeFalse();
    }

    private static void ExigeConfirmar(IRenderedComponent<RecordatorioPropuesto> componente, string aviso)
    {
        componente.Find(".recordatorio-propuesto-cambio").TextContent.Should().Contain(aviso);
        var aprobar = componente.FindAll(".drawer-pie button").Single(b => b.TextContent.Trim() == "Aprobar y enviar");
        aprobar.HasAttribute("disabled").Should().BeTrue("el segundo clic de un doble clic no aprueba lo que nadie ha visto");
        aprobar.GetAttribute("title").Should().Be("Confirma el destinatario antes de aprobar.");
    }

    /// <summary>La propuesta es de una versión que la página no enseña: ni se aprueba ni se confirma todavía.</summary>
    private static void ExigeActualizar(IRenderedComponent<RecordatorioPropuesto> componente)
    {
        componente.Find(".recordatorio-propuesto-cambio").TextContent.Should().Contain("La conversación ha cambiado desde que la abriste.")
            .And.NotContain("Confirmar destinatario");
        var aprobar = componente.FindAll(".drawer-pie button").Single(b => b.TextContent.Trim() == "Aprobar y enviar");
        aprobar.HasAttribute("disabled").Should().BeTrue("aprobaría sobre mensajes que nadie ha visto");
        aprobar.GetAttribute("title").Should().Be("Actualiza la conversación antes de aprobar.");
    }

    private static void Actualizar(IRenderedComponent<RecordatorioPropuesto> componente) =>
        componente.FindAll(".recordatorio-propuesto-cambio button").Single(b => b.TextContent.Trim() == "Actualizar conversación").Click();

    private static Boton BotonDeConfirmar(IRenderedComponent<RecordatorioPropuesto> componente) =>
        componente.FindComponents<Boton>().Single(b => b.Markup.Contains("Confirmar destinatario")).Instance;

    private static void ConfirmarDestinatario(IRenderedComponent<RecordatorioPropuesto> componente) =>
        componente.Find(".recordatorio-propuesto-cambio button").Click();

    private static Result ConversacionCambiada => Result.Fallo(Error.Crear(
        "Conversacion.CambioAntesDeEnviar", "La conversación ha cambiado y el mensaje no ha salido. Revísala y vuelve a enviarlo."));

    [Fact]
    public void Sin_texto_no_se_puede_aprobar_y_dice_por_que()
    {
        Proponer();
        var componente = Renderizar();
        Revisar(componente);

        componente.Find("textarea").Input("   ");

        var aprobar = componente.FindAll(".drawer-pie button").Single(b => b.TextContent.Trim() == "Aprobar y enviar");
        aprobar.HasAttribute("disabled").Should().BeTrue();
        aprobar.GetAttribute("title").Should().Be("Escribe el texto del recordatorio.");
    }

    [Fact]
    public async Task Descartar_no_envia_nada_y_Deshacer_lo_devuelve()
    {
        var propuesta = Proponer();
        var componente = Renderizar();
        Revisar(componente);

        Pulsar(componente, "Descartar");

        _mediator.Enviados.Should().ContainSingle().Which.Should().BeOfType<DescartarRecordatorioConversacionCommand>()
            .Which.PropuestaId.Should().Be(propuesta.PropuestaId);
        componente.FindAll(".recordatorio-propuesto").Should().BeEmpty();
        var aviso = Toasts.Mensajes.Should().ContainSingle(t => t.Mensaje == "Recordatorio descartado.").Subject;
        aviso.TextoAccion.Should().Be("Deshacer");

        await componente.InvokeAsync(() => aviso.OnAccion!());

        _mediator.Enviados.OfType<RestaurarRecordatorioConversacionCommand>().Should().ContainSingle()
            .Which.Should().Be(new RestaurarRecordatorioConversacionCommand(_conversacionId, propuesta.PropuestaId));
        componente.WaitForAssertion(() => componente.FindAll(".recordatorio-propuesto").Should().NotBeEmpty(
            "Deshacer la devuelve a propuesta"));
    }

    /// <summary>
    /// La vista «Propuestas» de la bandeja (L-16) sale de la misma definición de propuesta pendiente que esta fila: al descartar y al
    /// deshacer el descarte el componente avisa a la página para que recargue la lista y su cifra.
    /// </summary>
    [Fact]
    public async Task Descartar_y_Deshacer_avisan_a_la_pagina_para_que_recargue_la_lista()
    {
        Proponer();
        var avisos = 0;
        var componente = Render<RecordatorioPropuesto>(p => p
            .Add(c => c.ConversacionId, _conversacionId)
            .Add(c => c.Asunto, "Documentación de octubre")
            .Add(c => c.Estado, EstadoConversacion.EsperandoRespuestaExterna)
            .Add(c => c.OnDescartadoORestaurado, () => avisos++));
        Revisar(componente);

        Pulsar(componente, "Descartar");

        avisos.Should().Be(1, "descartar cambia la lista de propuestas pendientes");
        var aviso = Toasts.Mensajes.Should().ContainSingle(t => t.Mensaje == "Recordatorio descartado.").Subject;

        await componente.InvokeAsync(() => aviso.OnAccion!());

        avisos.Should().Be(2, "deshacer el descarte la devuelve a la lista");
    }

    [Fact]
    public async Task Deshacer_devuelve_el_texto_que_el_Gestor_CAE_habia_editado()
    {
        Proponer();
        var componente = Renderizar();
        Revisar(componente);
        componente.Find("textarea").Input("Texto mío");
        Pulsar(componente, "Descartar");

        var aviso = Toasts.Mensajes.Single(t => t.Mensaje == "Recordatorio descartado.");
        await componente.InvokeAsync(() => aviso.OnAccion!());

        Toasts.Mensajes.Should().Contain(t => t.Mensaje == "Recordatorio de nuevo propuesto.");
        Revisar(componente);
        Borrador(componente).Should().Be("Texto mío");
    }

    [Fact]
    public async Task Deshacer_no_repone_el_texto_por_defecto_si_se_habia_vaciado()
    {
        Proponer();
        var componente = Renderizar();
        Revisar(componente);
        componente.Find("textarea").Input("");
        Pulsar(componente, "Descartar");

        await componente.InvokeAsync(() => Toasts.Mensajes.Single(t => t.Mensaje == "Recordatorio descartado.").OnAccion!());

        Revisar(componente);
        Borrador(componente).Should().BeEmpty();
    }

    [Fact]
    public async Task Si_Deshacer_falla_lo_dice_y_no_vuelve_a_pintar_la_fila()
    {
        Proponer();
        _mediator.ResultadoRestaurar = Result.Fallo(PropuestaRecordatorioConversacion.ErrorEsperaTerminada);
        var componente = Renderizar();
        Revisar(componente);
        Pulsar(componente, "Descartar");

        var aviso = Toasts.Mensajes.Single(t => t.Mensaje == "Recordatorio descartado.");
        await componente.InvokeAsync(() => aviso.OnAccion!());

        Toasts.Mensajes.Should().Contain(t => t.Mensaje.Contains(PropuestaRecordatorioConversacion.ErrorEsperaTerminada.Mensaje));
        Toasts.Mensajes.Should().NotContain(t => t.Mensaje == "Recordatorio de nuevo propuesto.");
        componente.FindAll(".recordatorio-propuesto").Should().BeEmpty();
    }

    [Fact]
    public void Si_la_propuesta_deja_de_estar_vigente_con_el_drawer_abierto_se_cierra_y_se_dice()
    {
        Proponer();
        var componente = Renderizar();
        Revisar(componente);
        componente.Find("textarea").Input("A medias");

        _mediator.Propuesta = null;
        componente.Render(p => p.Add(c => c.Estado, EstadoConversacion.Abierta));

        componente.FindAll(".drawer-pie").Should().BeEmpty();
        Toasts.Mensajes.Should().Contain(t => t.Mensaje == "El recordatorio ya no está propuesto: la conversación ha cambiado.");
    }

    [Fact]
    public async Task Mientras_se_envia_la_primaria_dice_Enviando()
    {
        Proponer();
        var envio = new TaskCompletionSource<Result>();
        _mediator.EnvioPendiente = envio;
        var componente = Renderizar();
        Revisar(componente);

        Pulsar(componente, "Aprobar y enviar");

        componente.FindAll(".drawer-pie button").Select(b => b.TextContent.Trim()).Should().Contain("Enviando…");
        await componente.InvokeAsync(() => envio.SetResult(Result.Exito()));
    }

    private sealed class MediatorDeRecordatorio : IMediator
    {
        public RecordatorioPropuestoDto? Propuesta { get; set; }
        public Result ResultadoAprobar { get; set; } = Result.Exito();
        public Result ResultadoRestaurar { get; set; } = Result.Exito();
        public TaskCompletionSource<Result>? EnvioPendiente { get; set; }
        public TaskCompletionSource<Result>? DescartePendiente { get; set; }
        public Func<Task<RecordatorioPropuestoDto?>>? AlConsultar { get; set; }
        public int Consultas { get; private set; }
        public Action? AlAprobar { get; set; }
        public List<object> Enviados { get; } = [];
        private RecordatorioPropuestoDto? _resuelta;

        public Task<TResponse> Send<TResponse>(IRequest<TResponse> request, CancellationToken cancellationToken = default)
        {
            if (request is ObtenerRecordatorioPropuestoConversacionQuery)
            {
                Consultas++;
                return AlConsultar is null
                    ? Task.FromResult((TResponse)(object?)Propuesta!)
                    : (Task<TResponse>)(object)AlConsultar();
            }

            Enviados.Add(request);
            if (request is AprobarRecordatorioConversacionCommand) AlAprobar?.Invoke();
            if (request is AprobarRecordatorioConversacionCommand && EnvioPendiente is { } pendiente)
                return pendiente.Task.ContinueWith(t => (TResponse)(object)t.Result, TaskScheduler.Current);
            if (request is DescartarRecordatorioConversacionCommand && DescartePendiente is { } descarte)
                return descarte.Task.ContinueWith(t => (TResponse)(object)t.Result, TaskScheduler.Current);

            var resultado = request switch
            {
                AprobarRecordatorioConversacionCommand => ResultadoAprobar,
                RestaurarRecordatorioConversacionCommand => ResultadoRestaurar,
                _ => Result.Exito()
            };
            if (resultado.EsExitoso && request is AprobarRecordatorioConversacionCommand or DescartarRecordatorioConversacionCommand)
            {
                _resuelta = Propuesta;
                Propuesta = null;
            }
            if (resultado.EsExitoso && request is RestaurarRecordatorioConversacionCommand)
                Propuesta = _resuelta;
            return Task.FromResult((TResponse)(object)resultado);
        }

        public Task Send<TRequest>(TRequest request, CancellationToken cancellationToken = default) where TRequest : IRequest =>
            Task.CompletedTask;

        public Task<object?> Send(object request, CancellationToken cancellationToken = default) =>
            Task.FromResult<object?>(null);

        public IAsyncEnumerable<TResponse> CreateStream<TResponse>(IStreamRequest<TResponse> request, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public IAsyncEnumerable<object?> CreateStream(object request, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task Publish(object notification, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task Publish<TNotification>(TNotification notification, CancellationToken cancellationToken = default)
            where TNotification : INotification => Task.CompletedTask;
    }
}
