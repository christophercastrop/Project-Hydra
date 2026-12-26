using CaeManager.Application.Common;
using CaeManager.Application.Comunicaciones.AlertasCriticas;
using CaeManager.Application.Comunicaciones.Deteccion;
using CaeManager.Application.Plataforma;
using CaeManager.Application.Tests.Clientes;
using CaeManager.Application.Tests.Incidencias;
using CaeManager.Application.Tests.Notificaciones;
using CaeManager.Domain.Comunicaciones;
using CaeManager.Domain.Incidencias;
using CaeManager.Domain.Plataforma;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace CaeManager.Application.Tests.Comunicaciones;

public class AlertaCriticaServiceTests
{
    private const string CorreoPersonal = "persona@ejemplo.test";

    private readonly Guid _tenant = Guid.NewGuid();
    private readonly Guid _direccion = Guid.NewGuid();
    private readonly Guid _coordinador = Guid.NewGuid();
    private readonly Repositorio _repositorio = new();
    private readonly NotificacionUsuarioRepositorioFalso _avisos = new();
    private readonly Opciones _opciones = new();
    private readonly Opinion _opinion = new();
    private readonly QueVen _queVen = new();

    private bool _nivel0 = true;
    private bool _fallaElDirectorioDeCoordinadores;

    private AlertaCriticaService Crear(ILogger<AlertaCriticaService>? registro = null) =>
        new(_repositorio, _avisos, new Directorio(_direccion, _coordinador, () => _fallaElDirectorioDeCoordinadores), _queVen, new Tenant(_tenant),
            _opciones, _opinion, new Instruccion(_nivel0), registro ?? NullLogger<AlertaCriticaService>.Instance);

    [Fact]
    public async Task Sin_Nivel_0_la_alerta_determinista_sale_pero_el_texto_no_va_a_la_IA()
    {
        _nivel0 = false;
        var mensaje = new Mensaje(Guid.NewGuid(), DireccionMensaje.Entrante, CanalConversacion.Correo, "empresa@example.test", "Inspección de Trabajo", DateTime.UtcNow);
        await Crear().ProcesarAsync(mensaje, default);
        _opinion.Llamadas.Should().Be(0);
        _repositorio.Alertas.Should().ContainSingle().Which.ConfianzaIa.Should().BeNull();
        _avisos.Notificaciones.Should().HaveCount(2);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task El_Coordinador_CAE_solo_recibe_el_aviso_si_ve_la_conversacion_y_la_Direccion_CAE_siempre(bool confirmada)
    {
        var mensaje = new Mensaje(Guid.NewGuid(), DireccionMensaje.Entrante, CanalConversacion.Correo, "empresa@example.test", "Inspección de Trabajo", DateTime.UtcNow);
        await Crear().ProcesarAsync(mensaje, default);
        _avisos.Notificaciones.Select(n => n.UsuarioDestinatarioId).Should().Equal([_direccion, _coordinador], "control: la ve");
        _queVen.Preguntadas.Should().Equal([mensaje.ConversacionId]);

        _avisos.Notificaciones.Clear();
        _queVen.FueraDeCartera.Add(_coordinador);
        await Crear().AvisarAsync(_repositorio.Alertas.Single(), confirmada, default);
        _avisos.Notificaciones.Select(n => n.UsuarioDestinatarioId).Should().Equal([_direccion]);
    }

    [Fact]
    public async Task Si_falla_el_calculo_del_alcance_no_se_avisa_al_Coordinador_CAE_pero_si_a_la_Direccion_CAE()
    {
        _queVen.Lanza = true;
        var mensaje = new Mensaje(Guid.NewGuid(), DireccionMensaje.Entrante, CanalConversacion.Correo, "empresa@example.test", "Inspección de Trabajo", DateTime.UtcNow);
        await Crear().ProcesarAsync(mensaje, default);
        _repositorio.Alertas.Should().ContainSingle();
        _avisos.Notificaciones.Select(n => n.UsuarioDestinatarioId).Should().Equal([_direccion]);
    }

    /// <summary>Lo que falla es el alcance de los Coordinadores CAE: la decisión de quien confirma no se puede perder con él.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Confirmar_se_guarda_y_avisa_a_la_Direccion_CAE_aunque_falle_la_busqueda_de_Coordinadores_CAE(bool fallaElDirectorio)
    {
        var conversacion = new Conversacion("Requerimiento");
        _conversaciones.ListaConversaciones.Add(conversacion);
        _guardadas.Agregar(conversacion);
        await Crear().ProcesarAsync(conversacion.AgregarMensaje(DireccionMensaje.Entrante, CanalConversacion.Correo,
            "empresa@example.test", "Inspección de Trabajo", DateTime.UtcNow), default);
        var alerta = _repositorio.Alertas.Single();
        _avisos.Notificaciones.Clear();
        (_queVen.Lanza, _fallaElDirectorioDeCoordinadores) = (!fallaElDirectorio, fallaElDirectorio);
        var registro = new RegistroQueCapturaTodo<AlertaCriticaService>();
        var guardadosAntes = _unidad.VecesGuardado;

        (await Resolver(_direccion, registro).Handle(new(conversacion.Id, alerta.Id, true), default)).EsExitoso.Should().BeTrue();

        alerta.Estado.Should().Be(EstadoAlertaCritica.ConfirmadaYDerivada);
        _unidad.VecesGuardado.Should().Be(guardadosAntes + 1);
        _avisos.Notificaciones.Select(n => n.UsuarioDestinatarioId).Should().Equal([_direccion]);
        registro.DebeEstarLimpioDeDatosPersonales(CorreoPersonal);
        registro.Entradas.Should().ContainSingle(e => e.Nivel == LogLevel.Warning).Which.Contenido.Should()
            .Contain($"AlertaId={alerta.Id}").And.Contain("Diagnostico=InvalidOperationException");
    }

    [Fact]
    public async Task Una_cancelacion_mientras_se_busca_a_los_Coordinadores_CAE_se_propaga()
    {
        var mensaje = new Mensaje(Guid.NewGuid(), DireccionMensaje.Entrante, CanalConversacion.Correo, "empresa@example.test", "Inspección de Trabajo", DateTime.UtcNow);
        await Crear().ProcesarAsync(mensaje, default);
        using var cancelado = new CancellationTokenSource();
        await cancelado.CancelAsync();
        _queVen.Lanza = true;
        await Crear().Invoking(s => s.AvisarAsync(_repositorio.Alertas.Single(), true, cancelado.Token)).Should().ThrowAsync<Exception>();
    }

    [Fact]
    public async Task Un_entrante_automatico_no_alerta()
    {
        var conversacion = new Conversacion("Fuera de la oficina");
        await Crear().ProcesarAsync(conversacion.AgregarMensaje(DireccionMensaje.Entrante, CanalConversacion.Correo,
            "empresa@example.test", "Podrá dar lugar a acciones legales", DateTime.UtcNow, esAutomatico: true), default);
        _repositorio.Alertas.Should().BeEmpty();
        _avisos.Notificaciones.Should().BeEmpty();
    }

    [Fact]
    public async Task Un_fallo_del_repositorio_no_rompe_la_ingesta_pero_la_cancelacion_si_se_propaga()
    {
        _repositorio.Lanza = true;
        var mensaje = new Mensaje(Guid.NewGuid(), DireccionMensaje.Entrante, CanalConversacion.Correo, "empresa@example.test", "Inspección de Trabajo", DateTime.UtcNow);
        var registro = new RegistroQueCapturaTodo<AlertaCriticaService>();
        await Crear(registro).Invoking(s => s.ProcesarAsync(mensaje, default)).Should().NotThrowAsync();
        registro.DebeEstarLimpioDeDatosPersonales(CorreoPersonal);
        registro.Entradas.Should().ContainSingle(e => e.Nivel == LogLevel.Warning).Which.Contenido.Should()
            .Contain($"La detección de alerta crítica del mensaje {mensaje.Id} falló; la ingesta sigue.")
            .And.Contain($"MensajeId={mensaje.Id}").And.Contain("Diagnostico=InvalidOperationException");

        using var cancelado = new CancellationTokenSource();
        await cancelado.CancelAsync();
        await Crear().Invoking(s => s.ProcesarAsync(mensaje, cancelado.Token)).Should().ThrowAsync<Exception>();
    }

    private sealed class Instruccion(bool habilitada) : CaeManager.Application.Cumplimiento.IInstruccionTratamientoIaService
    {
        public Task<bool> EstaHabilitadaAsync(Guid tenantId, CancellationToken cancellationToken = default) => Task.FromResult(habilitada);
    }

    [Fact]
    public async Task En_triaje_hay_una_sola_alerta_y_solo_avisa_a_los_dos_perfiles_de_direccion()
    {
        var conversacion = new Conversacion("Requerimiento");
        var servicio = Crear();
        foreach (var texto in new[] { "Inspección de Trabajo", "Denuncia" })
            await servicio.ProcesarAsync(conversacion.AgregarMensaje(DireccionMensaje.Entrante, CanalConversacion.Correo, "empresa@example.test", texto, DateTime.UtcNow), default);
        _repositorio.Alertas.Should().ContainSingle().Which.OperadorCaeTenantId.Should().Be(_tenant);
        _avisos.Notificaciones.Select(n => n.UsuarioDestinatarioId).Should().BeEquivalentTo([_direccion, _coordinador]);
        _repositorio.Alertas[0].Estado.Should().Be(EstadoAlertaCritica.Pendiente);
        _repositorio.Alertas[0].ConfianzaIa.Should().Be(81);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Una_alerta_ya_resuelta_no_silencia_un_caso_critico_nuevo_del_mismo_hilo(bool confirmada)
    {
        var conversacion = new Conversacion("Hilo largo con la Empresa gestionada");
        var servicio = Crear();
        await servicio.ProcesarAsync(conversacion.AgregarMensaje(DireccionMensaje.Entrante, CanalConversacion.Correo, "empresa@example.test", "Denuncia", DateTime.UtcNow), default);
        _repositorio.Alertas[0].Resolver(confirmada, _direccion, DateTime.UtcNow);
        _avisos.Notificaciones.Clear();

        await servicio.ProcesarAsync(conversacion.AgregarMensaje(DireccionMensaje.Entrante, CanalConversacion.Correo, "empresa@example.test", "Requerimiento oficial de la Inspección de Trabajo", DateTime.UtcNow), default);
        await servicio.ProcesarAsync(conversacion.AgregarMensaje(DireccionMensaje.Entrante, CanalConversacion.Correo, "empresa@example.test", "Sanción", DateTime.UtcNow), default);

        _repositorio.Alertas.Should().HaveCount(2);
        _repositorio.Alertas[1].Estado.Should().Be(EstadoAlertaCritica.Pendiente);
        _repositorio.Alertas[1].MensajeId.Should().NotBe(_repositorio.Alertas[0].MensajeId);
        _avisos.Notificaciones.Select(n => n.UsuarioDestinatarioId).Should().BeEquivalentTo([_direccion, _coordinador]);
    }

    private const string CasoInicial = "Mañana viene la Inspección de Trabajo.";

    private Mensaje Recibir(Conversacion hilo, string cuerpo, CanalConversacion canal = CanalConversacion.Correo)
    {
        var mensaje = hilo.AgregarMensaje(DireccionMensaje.Entrante, canal, "empresa@example.test", cuerpo, DateTime.UtcNow);
        _repositorio.Mensajes.Add(mensaje);
        return mensaje;
    }

    [Theory]
    [InlineData(false, "Gracias.\r\n> " + CasoInicial)]
    [InlineData(true, "Gracias de nuevo.\n> " + CasoInicial)]
    [InlineData(true, "<p>Recibido.</p><blockquote type=\"cite\"><p>Mañana viene la <b>Inspección</b>&nbsp;de Trabajo.</p></blockquote>")]
    [InlineData(false, "Gràcies.<br>&gt; " + CasoInicial)]
    [InlineData(true, "Gracias.\nEl lunes a las 10:32, la empresa escribió:\n" + CasoInicial)]
    [InlineData(false, "Gràcies.\nEl dilluns a les 10:32, l'empresa va escriure:\n" + CasoInicial)]
    [InlineData(true, "<div>Gracias.</div><div class=\"gmail_quote\"><div class=\"gmail_attr\">El lun, la empresa escribió:</div><blockquote class=\"gmail_quote\" style=\"margin:0\"><div>" + CasoInicial + "</div></blockquote></div>")]
    [InlineData(true, "Gracias.\n> Mañana viene\n> la Inspección de Trabajo.")]
    [InlineData(false, "Gracias.\n> Lo miramos.\n>\n> El lunes a las 10:32, la empresa escribió:\n>> " + CasoInicial)]
    [InlineData(true, "<div>Gracias</div><div id=\"divRplyFwdMsg\">De: CAE</div><div>Lo miramos.</div><div id=\"x_divRplyFwdMsg\">De: empresa</div><div>" + CasoInicial + "</div>")]
    [InlineData(true, "<blockquote type=\"cite\">Mañana viene<blockquote style=\"margin-left:40px\">la Inspección de Trabajo.</blockquote></blockquote>")]
    [InlineData(false, "<p>Gracias.</p><blockquote type=\"cite\">Mañana viene la\r\nInspección de Trabajo.</blockquote>")]
    [InlineData(true, "Gracias.\nEl lunes a las 10:32, Ana <ana@example.test> escribió:\n> " + CasoInicial)]
    [InlineData(false, "<div>Recibido</div><div id=\"divRplyFwdMsg\">De: empresa</div><p>" + CasoInicial + "</p>")]
    public async Task Una_respuesta_que_solo_cita_el_caso_resuelto_conserva_su_decision(bool confirmada, string respuesta)
    {
        var hilo = new Conversacion("Consulta");
        var servicio = Crear();
        await servicio.ProcesarAsync(Recibir(hilo, CasoInicial), default);
        var inicial = _repositorio.Alertas.Single();
        inicial.Resolver(confirmada, _direccion, DateTime.UtcNow);
        _avisos.Notificaciones.Clear();

        await servicio.ProcesarAsync(Recibir(hilo, respuesta), default);

        _repositorio.Alertas.Should().ContainSingle().Which.Should().BeSameAs(inicial);
        inicial.Estado.Should().Be(confirmada ? EstadoAlertaCritica.ConfirmadaYDerivada : EstadoAlertaCritica.Descartada);
        _avisos.Notificaciones.Should().BeEmpty();
        _opinion.Llamadas.Should().Be(1);
    }

    [Theory]
    [InlineData("Nos notifican una sanción.\n> " + CasoInicial, "sanción")]
    [InlineData("<blockquote type=\"cite\">" + CasoInicial + "</blockquote>Hoy vuelve la Inspección de Trabajo.", "inspección de trabajo")]
    [InlineData("El lunes a las 10:32, la empresa escribió:\n> " + CasoInicial + "\nHoy vuelve la Inspección de Trabajo.", "inspección de trabajo")]
    public async Task La_alerta_y_la_segunda_opinion_recogen_el_caso_nuevo_junto_a_una_cita_resuelta(string respuesta, string expresion)
    {
        var hilo = new Conversacion("Consulta");
        var servicio = Crear();
        await servicio.ProcesarAsync(Recibir(hilo, CasoInicial), default);
        _repositorio.Alertas.Single().Resolver(false, _direccion, DateTime.UtcNow);
        var nuevo = Recibir(hilo, respuesta);

        await servicio.ProcesarAsync(nuevo, default);

        _repositorio.Alertas.Should().HaveCount(2);
        var pendiente = _repositorio.Alertas.Single(a => a.Estado == EstadoAlertaCritica.Pendiente);
        pendiente.MensajeId.Should().Be(nuevo.Id);
        pendiente.ExpresionDetectada.Should().Be(expresion);
        pendiente.TextoDisparador.Should().NotContain(CasoInicial);
        _opinion.UltimoTexto.Should().Be(pendiente.TextoDisparador);
    }

    [Theory]
    [InlineData("Ha llegado otra denuncia.")]
    [InlineData("El viernes viene la Inspección de Trabajo.")]
    public async Task Una_cita_que_anade_texto_a_lo_resuelto_alerta_y_ensena_el_texto_anadido(string anadido)
    {
        var hilo = new Conversacion("Consulta");
        var servicio = Crear();
        await servicio.ProcesarAsync(Recibir(hilo, CasoInicial), default);
        _repositorio.Alertas.Single().Resolver(false, _direccion, DateTime.UtcNow);

        await servicio.ProcesarAsync(Recibir(hilo, "> " + CasoInicial + "\n> " + anadido), default);

        _repositorio.Alertas.Single(a => a.Estado == EstadoAlertaCritica.Pendiente).TextoDisparador.Should().Contain(anadido);
    }

    [Theory]
    [InlineData("<blockquote type=\"cite\">" + CasoInicial + "\n<blockquote style=\"margin-left:40px\">Ahora en otra obra.</blockquote></blockquote>")]
    [InlineData("<blockquote type=\"cite\">" + CasoInicial + "<p>Ahora en otra obra.</p></blockquote>")]
    [InlineData("<blockquote type=\"cite\"><blockquote style=\"margin-left:40px\">Ahora en otra obra.</blockquote>" + CasoInicial + "</blockquote>")]
    [InlineData("<div id=\"divRplyFwdMsg\">De: empresa</div><div>" + CasoInicial + "</div><blockquote style=\"margin-left:40px\">Ahora en otra obra.</blockquote>")]
    public async Task Un_texto_con_sangria_dentro_de_la_cita_se_compara_con_ella(string respuesta)
    {
        var hilo = new Conversacion("Consulta");
        var servicio = Crear();
        await servicio.ProcesarAsync(Recibir(hilo, CasoInicial), default);
        _repositorio.Alertas.Single().Resolver(false, _direccion, DateTime.UtcNow);

        await servicio.ProcesarAsync(Recibir(hilo, respuesta), default);

        _repositorio.Alertas.Single(a => a.Estado == EstadoAlertaCritica.Pendiente).TextoDisparador.Should().Contain("Ahora en otra obra.");
    }

    [Theory]
    [InlineData(" ")]
    [InlineData("\n")]
    [InlineData("\r\n")]
    public async Task Un_salto_del_codigo_HTML_no_convierte_un_parrafo_nuevo_en_una_cita(string separador)
    {
        var hilo = new Conversacion("Consulta");
        var servicio = Crear();
        await servicio.ProcesarAsync(Recibir(hilo, "<p>Obra A &gt; Riesgos &gt; Denuncia</p>"), default);
        _repositorio.Alertas.Single().Resolver(false, _direccion, DateTime.UtcNow);

        await servicio.ProcesarAsync(Recibir(hilo, $"<p>Obra B{separador}&gt; Riesgos &gt; Denuncia</p>"), default);

        _repositorio.Alertas.Single(a => a.Estado == EstadoAlertaCritica.Pendiente).TextoDisparador.Should().Contain("Obra B");
    }

    [Theory]
    [InlineData("Ha vuelto a pasar hoy.")]
    [InlineData("Hoy vuelve a pasar.")]
    [InlineData("Ayer volvió a ocurrir.")]
    [InlineData("El caso se ha repetido.")]
    [InlineData("Se repite cada semana.")]
    [InlineData("Avui ha tornat a passar.")]
    [InlineData("Torna a passar.")]
    [InlineData("S’ha repetit avui.")]
    public async Task Si_el_texto_nuevo_dice_que_se_ha_repetido_la_cita_resuelta_alerta(string nuevo)
    {
        var hilo = new Conversacion("Consulta");
        var servicio = Crear();
        await servicio.ProcesarAsync(Recibir(hilo, CasoInicial), default);
        _repositorio.Alertas.Single().Resolver(false, _direccion, DateTime.UtcNow);

        await servicio.ProcesarAsync(Recibir(hilo, nuevo + "\n> " + CasoInicial), default);

        _repositorio.Alertas.Single(a => a.Estado == EstadoAlertaCritica.Pendiente).TextoDisparador.Should().Contain(nuevo);
    }

    [Fact]
    public async Task La_repeticion_que_solo_figura_en_la_cita_resuelta_no_alerta()
    {
        const string caso = "Ha vuelto a venir la Inspección de Trabajo.";
        var hilo = new Conversacion("Consulta");
        var servicio = Crear();
        await servicio.ProcesarAsync(Recibir(hilo, caso), default);
        _repositorio.Alertas.Single().Resolver(true, _direccion, DateTime.UtcNow);

        await servicio.ProcesarAsync(Recibir(hilo, "Gracias.\n> " + caso), default);

        _repositorio.Alertas.Should().ContainSingle();
    }

    [Fact]
    public async Task Una_expresion_que_continua_fuera_de_la_cita_cuenta_como_caso_nuevo()
    {
        var hilo = new Conversacion("Consulta");
        var servicio = Crear();
        await servicio.ProcesarAsync(Recibir(hilo, CasoInicial + "\nAcción"), default);
        _repositorio.Alertas.Single().Resolver(true, _direccion, DateTime.UtcNow);

        await servicio.ProcesarAsync(Recibir(hilo, "<blockquote type=\"cite\">" + CasoInicial + "<br>Acción</blockquote>legal"), default);

        var nueva = _repositorio.Alertas.Single(a => a.Estado == EstadoAlertaCritica.Pendiente);
        nueva.ExpresionDetectada.Should().Be("acción legal");
    }

    [Fact]
    public async Task La_cita_se_compara_con_todas_las_decisiones_del_propio_hilo_y_el_reenvio_se_evalua_por_entero()
    {
        var hilo = new Conversacion("Consulta");
        var servicio = Crear();
        foreach (var caso in new[] { CasoInicial, "Hay una denuncia." })
        {
            await servicio.ProcesarAsync(Recibir(hilo, caso), default);
            _repositorio.Alertas.Last().Resolver(true, _direccion, DateTime.UtcNow);
        }

        var cita = "<blockquote type=\"cite\">" + CasoInicial + "</blockquote>";
        await servicio.ProcesarAsync(Recibir(hilo, "Gracias." + cita), default);
        _repositorio.Alertas.Should().HaveCount(2);

        var otro = Recibir(new Conversacion("Otro asunto"), cita);
        var reenvio = Recibir(hilo, "---------- Mensaje reenviado ----------" + cita);
        await servicio.ProcesarAsync(otro, default);
        await servicio.ProcesarAsync(reenvio, default);
        _repositorio.Alertas.Where(a => a.Estado == EstadoAlertaCritica.Pendiente)
            .Select(a => a.MensajeId).Should().BeEquivalentTo([otro.Id, reenvio.Id]);
    }

    [Theory]
    [InlineData("<div class=\"gmail_quote\"><div class=\"gmail_attr\">El lun, CAE escribió:</div><blockquote class=\"gmail_quote\">¿Alguna novedad?</blockquote><div>" + CasoInicial + "</div></div>")]
    [InlineData("<blockquote type=\"cite\">" + CasoInicial + "</blockquote><div>" + CasoInicial + "</div>")]
    [InlineData("> ¿Alguna novedad?\n" + CasoInicial)]
    [InlineData("El lunes a las 10:32, CAE escribió:\n¿Alguna novedad?\n\n" + CasoInicial)]
    [InlineData("El lunes a las 10:32, la empresa escribió:\n" + CasoInicial + "\n\n" + CasoInicial)]
    [InlineData("<div id=\"divRplyFwdMsg\">De: CAE</div><div>¿Alguna novedad?</div><div>" + CasoInicial + "</div>")]
    [InlineData("<div id=\"divRplyFwdMsg\">De: CAE</div><blockquote type=\"cite\">¿Alguna novedad?</blockquote><div>" + CasoInicial + "</div>")]
    [InlineData("<div>Os reenvío esto.</div><div id=\"divRplyFwdMsg\">Asunto: Citación</div><div>Se le cita el 14 de enero.</div><div>" + CasoInicial + "</div>")]
    [InlineData("¿Qué hacemos?<blockquote type=\"cite\">Se le cita el 14 de enero.<br>" + CasoInicial + "</blockquote>")]
    [InlineData("<blockquote style=\"margin:0 0 0 40px\">" + CasoInicial + "</blockquote>")]
    [InlineData("<blockquote style=\"margin:0 0 0 40px\"><blockquote type=\"cite\">¿Alguna novedad?</blockquote>" + CasoInicial + "</blockquote>")]
    [InlineData("<div id=\"divRplyFwdMsg\">De: CAE</div><div>&gt;&gt; ¿Alguna novedad?</div><div>" + CasoInicial + "</div>")]
    [InlineData("> ¿Alguna novedad?\nEl lunes a las 10:32, la empresa escribió:\n" + CasoInicial)]
    [InlineData("El encargado de la otra obra nos escribió:\n" + CasoInicial)]
    [InlineData("On site they wrote:\n" + CasoInicial)]
    [InlineData("Gracias.\n" + CasoInicial)]
    [InlineData("Gracias.\n> ana viene la Inspección de Trabajo.")]
    [InlineData("Gracias.\n> Nos lo repiten: " + CasoInicial)]
    public async Task Una_linea_escrita_de_nuevo_o_que_anade_texto_a_la_cita_cuenta_como_caso_nuevo(string respuesta)
    {
        var hilo = new Conversacion("Consulta");
        var servicio = Crear();
        await servicio.ProcesarAsync(Recibir(hilo, CasoInicial), default);
        _repositorio.Alertas.Single().Resolver(false, _direccion, DateTime.UtcNow);

        await servicio.ProcesarAsync(Recibir(hilo, respuesta), default);

        _repositorio.Alertas.Should().HaveCount(2);
    }

    [Fact]
    public async Task En_WhatsApp_un_texto_con_forma_de_cita_cuenta_como_caso_nuevo()
    {
        var hilo = new Conversacion("Consulta");
        var servicio = Crear();
        await servicio.ProcesarAsync(Recibir(hilo, CasoInicial), default);
        _repositorio.Alertas.Single().Resolver(false, _direccion, DateTime.UtcNow);

        await servicio.ProcesarAsync(Recibir(hilo, "> " + CasoInicial, CanalConversacion.WhatsApp), default);

        _repositorio.Alertas.Should().HaveCount(2);
    }

    [Theory]
    [InlineData(199, 1)]
    [InlineData(200, 2)]
    public async Task Pasado_el_tope_de_citas_comparadas_se_alerta(int anteriores, int alertas)
    {
        var hilo = new Conversacion("Consulta");
        var servicio = Crear();
        await servicio.ProcesarAsync(Recibir(hilo, CasoInicial), default);
        _repositorio.Alertas.Single().Resolver(false, _direccion, DateTime.UtcNow);
        var otras = string.Concat(Enumerable.Repeat("> Gracias.\nRecibido.\n", anteriores));

        await servicio.ProcesarAsync(Recibir(hilo, otras + "> " + CasoInicial), default);

        _repositorio.Alertas.Should().HaveCount(alertas);
    }

    [Fact]
    public async Task Si_no_se_pueden_leer_las_decisiones_anteriores_la_alerta_se_crea()
    {
        var hilo = new Conversacion("Consulta");
        var servicio = Crear();
        await servicio.ProcesarAsync(Recibir(hilo, CasoInicial), default);
        _repositorio.Alertas.Single().Resolver(false, _direccion, DateTime.UtcNow);
        _repositorio.FallaAlLeerResueltos = true;

        await servicio.ProcesarAsync(Recibir(hilo, "Gracias.\n> " + CasoInicial), default);

        _repositorio.LecturasDeResueltos.Should().Be(1);
        _repositorio.Alertas.Should().HaveCount(2);
    }

    [Fact]
    public async Task Una_segunda_opinion_fallida_no_suprime_la_alerta()
    {
        _opinion.Falla = true;
        var mensaje = new Mensaje(Guid.NewGuid(), DireccionMensaje.Entrante, CanalConversacion.WhatsApp, "+34600000000", "Sanció", DateTime.UtcNow);
        var registro = new RegistroQueCapturaTodo<AlertaCriticaService>();
        await Crear(registro).ProcesarAsync(mensaje, default);
        _repositorio.Alertas.Should().ContainSingle().Which.ConfianzaIa.Should().BeNull();
        _avisos.Notificaciones.Should().HaveCount(2);
        registro.DebeEstarLimpioDeDatosPersonales(CorreoPersonal);
        registro.Entradas.Should().ContainSingle(e => e.Nivel == LogLevel.Warning).Which.Contenido.Should()
            .Contain($"Segunda opinión de alerta crítica no disponible para el mensaje {mensaje.Id}.")
            .And.Contain($"MensajeId={mensaje.Id}").And.Contain("Diagnostico=HttpRequestException");
    }

    [Fact]
    public async Task Un_saliente_no_consulta_ni_la_IA_ni_el_directorio()
    {
        await Crear().ProcesarAsync(new Mensaje(Guid.NewGuid(), DireccionMensaje.Saliente, CanalConversacion.Correo,
            "propio@example.test", "Inspección de Trabajo", DateTime.UtcNow), default);
        _repositorio.Alertas.Should().BeEmpty();
        _avisos.Notificaciones.Should().BeEmpty();
        _opinion.Llamadas.Should().Be(0);
    }

    [Fact]
    public async Task Las_reglas_son_independientes_por_Operador_Cae()
    {
        _opciones.CurrentValue.ExpresionesPorOperadorCae[_tenant] = ["jutjat"];
        var mensaje = new Mensaje(Guid.NewGuid(), DireccionMensaje.Entrante, CanalConversacion.Correo, "empresa@example.test", "Denuncia", DateTime.UtcNow);
        await Crear().ProcesarAsync(mensaje, default);
        _repositorio.Alertas.Should().BeEmpty();
        _opciones.CurrentValue.ExpresionesPorOperadorCae[_tenant] = ["denuncia"];
        await Crear().ProcesarAsync(mensaje, default);
        _repositorio.Alertas.Should().ContainSingle();
    }

    [Theory]
    [InlineData("DireccionCae", true)]
    [InlineData("CoordinadorCae", true)]
    [InlineData("Administrador", false)]
    [InlineData("GestorCae", false)]
    [InlineData("Consulta", false)]
    [InlineData("Cliente", false)]
    [InlineData(null, false)]
    public async Task Solo_la_Direccion_Cae_y_el_Coordinador_Cae_pueden_decidir(string? rol, bool permitido)
    {
        var persona = Guid.NewGuid();
        var acceso = new AccesoAlertaCritica(new CurrentUserServiceFalso(persona, rol, _tenant),
            new Sesion(), new Tenant(_tenant), null!, null!, new DirectorioUsuariosServiceFalso());
        (await acceso.PersonaQuePuedeResolverAsync(default)).Should().Be(permitido ? persona : null);
    }

    [Theory]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    [InlineData(false, false, true)]
    public async Task Se_rechazan_sesiones_privilegiadas_cuentas_desactivadas_y_otro_Tenant(bool privilegiada, bool desactivada, bool otroTenant)
    {
        var acceso = new AccesoAlertaCritica(new CurrentUserServiceFalso(Guid.NewGuid(), "DireccionCae", otroTenant ? Guid.NewGuid() : _tenant),
            new Sesion(privilegiada), new Tenant(_tenant), null!, null!, new DirectorioUsuariosServiceFalso(cuentaActivaConRol: !desactivada));
        (await acceso.PersonaQuePuedeResolverAsync(default)).Should().BeNull();
    }

    private readonly ComunicacionesQueryContextFalso _conversaciones = new();
    private readonly ConversacionRepositorioFalso _guardadas = new();
    private readonly DescarteCambiosPendientesFalso _descarte = new();
    private readonly IncidenciaRepositorioFalso _incidencias = new();
    private readonly UnitOfWorkFalso _unidad = new();

    private AccesoAlertaCritica Acceso(Guid persona) => new(new CurrentUserServiceFalso(persona, "DireccionCae", _tenant), new Sesion(),
        new Tenant(_tenant), _conversaciones, new AlcanceDatosServiceFalso(), new DirectorioUsuariosServiceFalso());

    private ResolverAlertaCriticaCommandHandler Resolver(Guid persona, ILogger<AlertaCriticaService>? registro = null) =>
        new(_repositorio, Acceso(persona), Crear(registro), _incidencias, new AlcanceDatosServiceFalso(), _guardadas, _unidad, _descarte);

    private DeshacerDerivacionAlertaCriticaCommandHandler Deshacer(Guid persona) =>
        new(_repositorio, Acceso(persona), _incidencias, new AlcanceDatosServiceFalso(), _avisos, _guardadas, _unidad, _descarte);

    /// <summary>Alerta Pendiente de una conversación nueva, confirmada y derivada por la Dirección CAE con una Incidencia registrada.</summary>
    private async Task<(Conversacion Conversacion, AlertaCriticaConversacion Alerta, Incidencia Incidencia)> DerivadaConIncidenciaAsync()
    {
        var conversacion = new Conversacion("Requerimiento");
        _conversaciones.ListaConversaciones.Add(conversacion);
        _guardadas.Agregar(conversacion);
        await Crear().ProcesarAsync(conversacion.AgregarMensaje(DireccionMensaje.Entrante, CanalConversacion.Correo,
            "empresa@example.test", "Inspección de Trabajo", DateTime.UtcNow), default);
        var alerta = _repositorio.Alertas.Single();
        var incidencia = new Incidencia(Guid.NewGuid(), null, CaeManager.Domain.Incidencias.TipoIncidencia.Incumplimiento,
            CaeManager.Domain.Incidencias.GravedadIncidencia.Grave, DateOnly.FromDateTime(DateTime.UtcNow), "Inspección de Trabajo");
        _incidencias.Agregar(incidencia);
        (await Resolver(_direccion).Handle(new(conversacion.Id, alerta.Id, true, incidencia.Id), default)).EsExitoso.Should().BeTrue();
        return (conversacion, alerta, incidencia);
    }

    [Fact]
    public async Task Deshacer_devuelve_la_alerta_a_Pendiente_elimina_la_Incidencia_y_retira_solo_los_avisos_derivado()
    {
        var (conversacion, alerta, incidencia) = await DerivadaConIncidenciaAsync();
        alerta.IncidenciaId.Should().Be(incidencia.Id);
        var derivados = _avisos.Notificaciones.Where(n => n.EventoOrigenId == incidencia.Id).ToList();
        derivados.Select(n => n.UsuarioDestinatarioId).Should().BeEquivalentTo([_direccion, _coordinador]);
        var guardadosAntes = _unidad.VecesGuardado;

        (await Deshacer(_direccion).Handle(new(conversacion.Id, alerta.Id, incidencia.Id), default)).EsExitoso.Should().BeTrue();

        alerta.Estado.Should().Be(EstadoAlertaCritica.Pendiente);
        alerta.IncidenciaId.Should().BeNull();
        alerta.DecisionPorUsuarioId.Should().BeNull();
        incidencia.EstaEliminado.Should().BeTrue();
        derivados.Should().OnlyContain(n => n.Leida);
        _avisos.Notificaciones.Where(n => n.EventoOrigenId is null).Should().HaveCount(2).And.OnlyContain(n => !n.Leida);
        _unidad.VecesGuardado.Should().Be(guardadosAntes + 1);
    }

    [Fact]
    public async Task Deshacer_no_cambia_nada_si_entre_tanto_llego_otra_alerta_Pendiente_a_la_conversacion()
    {
        var (conversacion, alerta, incidencia) = await DerivadaConIncidenciaAsync();
        await Crear().ProcesarAsync(conversacion.AgregarMensaje(DireccionMensaje.Entrante, CanalConversacion.Correo,
            "empresa@example.test", "Denuncia", DateTime.UtcNow), default);
        _repositorio.Alertas.Should().HaveCount(2);
        var guardadosAntes = _unidad.VecesGuardado;

        var resultado = await Deshacer(_direccion).Handle(new(conversacion.Id, alerta.Id, incidencia.Id), default);

        resultado.Error.Codigo.Should().Be("AlertaCritica.OtraPendiente");
        alerta.Estado.Should().Be(EstadoAlertaCritica.ConfirmadaYDerivada);
        alerta.IncidenciaId.Should().Be(incidencia.Id);
        incidencia.EstaEliminado.Should().BeFalse();
        _avisos.Notificaciones.Where(n => n.EventoOrigenId == incidencia.Id).Should().OnlyContain(n => !n.Leida);
        _unidad.VecesGuardado.Should().Be(guardadosAntes);
    }

    [Fact]
    public async Task Solo_quien_derivo_y_con_su_Incidencia_puede_deshacer()
    {
        var (conversacion, alerta, incidencia) = await DerivadaConIncidenciaAsync();

        (await Deshacer(_coordinador).Handle(new(conversacion.Id, alerta.Id, incidencia.Id), default)).Error.Codigo.Should().Be("AlertaCritica.NoDeshacible");
        (await Deshacer(_direccion).Handle(new(conversacion.Id, alerta.Id, Guid.NewGuid()), default)).Error.Codigo.Should().Be("AlertaCritica.NoDeshacible");
        (await Deshacer(_direccion).Handle(new(Guid.NewGuid(), alerta.Id, incidencia.Id), default)).EsFallido.Should().BeTrue();
        // La Incidencia fuera del alcance de gestión de quien deshace tampoco se elimina.
        var sinCentro = new DeshacerDerivacionAlertaCriticaCommandHandler(_repositorio, Acceso(_direccion), _incidencias,
            new AlcanceDatosServiceFalso(centroIdsParaGestion: []), _avisos, _guardadas, _unidad, _descarte);
        (await sinCentro.Handle(new(conversacion.Id, alerta.Id, incidencia.Id), default)).Error.Codigo.Should().Be("AlertaCritica.IncidenciaNoDisponible");

        alerta.Estado.Should().Be(EstadoAlertaCritica.ConfirmadaYDerivada);
        incidencia.EstaEliminado.Should().BeFalse();
    }

    [Fact]
    public async Task Resolver_solo_actua_sobre_la_alerta_Pendiente_que_se_mostro()
    {
        var conversacion = new Conversacion("Requerimiento");
        _conversaciones.ListaConversaciones.Add(conversacion);
        _guardadas.Agregar(conversacion);
        await Crear().ProcesarAsync(conversacion.AgregarMensaje(DireccionMensaje.Entrante, CanalConversacion.Correo,
            "empresa@example.test", "Denuncia", DateTime.UtcNow), default);
        var mostrada = _repositorio.Alertas.Single();

        (await Resolver(_direccion).Handle(new(conversacion.Id, Guid.NewGuid(), false), default)).Error.Codigo.Should().Be("AlertaCritica.NoPendiente");
        (await Resolver(_direccion).Handle(new(conversacion.Id, mostrada.Id, false, Guid.NewGuid()), default)).Error.Codigo.Should().Be("AlertaCritica.IncidenciaNoDisponible");
        mostrada.Estado.Should().Be(EstadoAlertaCritica.Pendiente);

        (await Resolver(_direccion).Handle(new(conversacion.Id, mostrada.Id, false), default)).EsExitoso.Should().BeTrue();
        mostrada.Estado.Should().Be(EstadoAlertaCritica.Descartada);
    }

    private sealed class Repositorio : IAlertaCriticaRepository
    {
        public List<AlertaCriticaConversacion> Alertas { get; } = [];
        public bool Lanza { get; set; }
        public void Agregar(AlertaCriticaConversacion alerta) => Alertas.Add(alerta);
        public Task<AlertaCriticaConversacion?> ObtenerPendientePorConversacionAsync(Guid id, CancellationToken ct) =>
            Lanza ? throw new InvalidOperationException(CorreoPersonal)
                : Task.FromResult(Alertas.FirstOrDefault(a => a.ConversacionId == id && a.Estado == EstadoAlertaCritica.Pendiente));
        public Task<AlertaCriticaConversacion?> ObtenerVigentePorConversacionAsync(Guid id, CancellationToken ct) =>
            Task.FromResult(Alertas.Where(a => a.ConversacionId == id).OrderByDescending(a => a.Estado == EstadoAlertaCritica.Pendiente)
                .ThenByDescending(a => a.DetectadaEnUtc).FirstOrDefault());
        public Task<AlertaCriticaConversacion?> ObtenerPorIdAsync(Guid id, CancellationToken ct) => Task.FromResult(Alertas.FirstOrDefault(a => a.Id == id));
        public List<Mensaje> Mensajes { get; } = [];
        public bool FallaAlLeerResueltos { get; set; }
        public int LecturasDeResueltos { get; private set; }
        public Task<IReadOnlyList<string>> ObtenerCuerposResueltosAsync(Guid conversacionId, Guid mensajeActualId, CancellationToken ct)
        {
            LecturasDeResueltos++;
            return FallaAlLeerResueltos ? throw new InvalidOperationException("Lectura no disponible.") : Task.FromResult<IReadOnlyList<string>>(Alertas.Where(a => a.ConversacionId == conversacionId && a.MensajeId != mensajeActualId
                && a.Estado != EstadoAlertaCritica.Pendiente).Join(Mensajes, a => a.MensajeId, m => m.Id, (_, m) => m.CuerpoHtml).ToList());
        }
    }
    private sealed class QueVen : ICoordinadoresQueVenConversacion
    {
        public HashSet<Guid> FueraDeCartera { get; } = [];
        public List<Guid> Preguntadas { get; } = [];
        public bool Lanza { get; set; }
        public Task<IReadOnlyList<Guid>> FiltrarAsync(Guid conversacionId, IReadOnlyCollection<Guid> coordinadores, CancellationToken ct)
        {
            if (Lanza) throw new InvalidOperationException(CorreoPersonal);
            Preguntadas.Add(conversacionId);
            return Task.FromResult<IReadOnlyList<Guid>>(coordinadores.Where(c => !FueraDeCartera.Contains(c)).ToList());
        }
    }
    private sealed class Tenant(Guid id) : ITenantActual { public Guid? TenantId => id; }
    private sealed class Opinion : ISegundaOpinionCriticaIa
    {
        public bool Falla { get; set; }
        public int Llamadas { get; private set; }
        public string? UltimoTexto { get; private set; }
        public Task<SegundaOpinionCritica?> EvaluarAsync(string texto, CancellationToken ct)
        {
            UltimoTexto = texto;
            Llamadas++;
            if (Falla) throw new HttpRequestException(CorreoPersonal);
            return Task.FromResult<SegundaOpinionCritica?>(new(false, 81));
        }
    }
    private sealed class Opciones : IOptionsMonitor<AlertasCriticasOptions>
    {
        public AlertasCriticasOptions CurrentValue { get; } = new();
        public AlertasCriticasOptions Get(string? name) => CurrentValue;
        public IDisposable? OnChange(Action<AlertasCriticasOptions, string?> listener) => null;
    }
    private sealed class Sesion(bool activa = false) : ISesionPrivilegiadaActual
    {
        public Task<SesionPrivilegiadaActiva?> ObtenerAsync(CancellationToken ct = default) => RevalidarAsync(ct);
        public Task<SesionPrivilegiadaActiva?> RevalidarAsync(CancellationToken ct = default) => Task.FromResult<SesionPrivilegiadaActiva?>(
            activa ? new(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), CapacidadPrivilegio.Impersonacion, null) : null);
    }
    private sealed class Directorio(Guid direccion, Guid coordinador, Func<bool> fallanLosCoordinadores) : IDirectorioUsuariosService
    {
        public Task<Guid?> ObtenerTenantDeUsuarioAsync(Guid id, CancellationToken ct = default) => Task.FromResult<Guid?>(null);
        public Task<bool> EsVisibleEnTenantActualAsync(Guid id, CancellationToken ct = default) => Task.FromResult(true);
        public Task<IReadOnlyDictionary<Guid, string>> ObtenerNombresVisiblesAsync(IReadOnlyCollection<Guid> ids, CancellationToken ct = default) => Task.FromResult<IReadOnlyDictionary<Guid, string>>(new Dictionary<Guid, string>());
        public Task<bool> EsCuentaActivaConRolAsync(Guid id, Guid tenant, string rol, CancellationToken ct = default) => Task.FromResult(true);
        public Task<IReadOnlyList<Guid>> ObtenerCuentasActivasConRolAsync(Guid tenant, string rol, CancellationToken ct = default) => Task.FromResult<IReadOnlyList<Guid>>(rol switch
        {
            "DireccionCae" => [direccion],
            "CoordinadorCae" => fallanLosCoordinadores() ? throw new InvalidOperationException(CorreoPersonal) : [coordinador],
            _ => throw new InvalidOperationException("No se debe avisar a otros perfiles.")
        });
    }
}
