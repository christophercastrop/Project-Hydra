using CaeManager.Application.Common;
using CaeManager.Application.Comunicaciones;
using CaeManager.Application.Integraciones;
using CaeManager.Application.Tests.Clientes;
using CaeManager.Application.Tests.Common;
using CaeManager.Application.Tests.Comunicaciones;
using CaeManager.Domain.Empresas;
using CaeManager.Domain.Comunicaciones;
using CaeManager.Domain.Integraciones;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace CaeManager.Application.Tests.Integraciones;

public class IngestaWebhookWhatsAppServiceTests
{
    private const string Telefono = "+34600111222";
    private const string PhoneNumberId = "111222333";

    private readonly ConexionIntegracionRepositorioFalso _conexiones = new();
    private readonly LineaWhatsAppRepositorioFalso _lineas = new();
    private readonly ConversacionRepositorioFalso _conversaciones = new() { LoAgregadoQuedaPendiente = true };
    private readonly ContactoWhatsAppRepositorioFalso _contactos = new();
    private readonly EmpresaRepositorioFalso _clientes = new();
    private readonly WhatsAppCloudApiClientFalso _whatsApp = new();
    private readonly UnitOfWorkFalso _unitOfWork = new();
    private readonly DescarteCambiosPendientesFalso _descarte;
    private readonly EventoWebhookRepositorioFalso _eventos = new();

    public IngestaWebhookWhatsAppServiceTests() => _descarte = new(_conversaciones);

    private IngestaWebhookWhatsAppService CrearServicio(
        IUnitOfWork? unitOfWork = null, ILogger<IngestaWebhookWhatsAppService>? registro = null) =>
        new(_conexiones, _lineas, _conversaciones, _contactos, _clientes, _whatsApp,
            new FileStorageServiceFalso(), unitOfWork ?? _unitOfWork, new CaeManager.Application.Tests.Comunicaciones.AlertaCriticaServiceFalso(), registro ?? NullLogger<IngestaWebhookWhatsAppService>.Instance, new CaeManager.Application.Tests.Comunicaciones.IntencionConversacionServiceFalso(),
            _descarte, _eventos, ResponsableBuzonElegibleDePrueba.ConCuentas(new CuentasActivasSalvo()),
            ResponsableBuzonElegibleDePrueba.Reteniendo(
                new CuentasActivasSalvo(), ResponsableBuzonElegibleDePrueba.ConCuentas(new CuentasActivasSalvo())),
            new TransaccionDeComandoFalsa());

    private ConexionIntegracion CrearLinea(
        ModoAsignacionLinea modo, Guid? comercialId = null, IReadOnlyList<Guid>? pool = null,
        string? mensajeAutoTriage = null, Guid? clienteId = null)
    {
        var conexion = new ConexionIntegracion("+34686543364", "Línea de prueba", clienteId, ProveedorIntegracion.WhatsApp);
        _conexiones.Agregar(conexion);

        var linea = new LineaWhatsApp(conexion.Id, PhoneNumberId, "waba-1", "+34686543364", "token", modo, comercialId, mensajeAutoTriage);
        if (pool is not null) linea.ReemplazarMiembrosPool(pool);
        _lineas.Agregar(linea);

        return conexion;
    }

    private static MensajeEntranteWhatsAppDto MensajeTexto(string wamid, string texto = "Hola") =>
        new(wamid, Telefono, "Chris", "text", texto, null, null, null, DateTime.UtcNow);

    private void ConfigurarNotificacion(
        IReadOnlyList<MensajeEntranteWhatsAppDto>? mensajes = null, IReadOnlyList<EstadoMensajeWhatsAppDto>? estados = null) =>
        _whatsApp.NotificacionADevolver = new NotificacionWhatsAppDto(PhoneNumberId, mensajes ?? [], estados ?? []);

    [Fact]
    public async Task Contacto_conocido_enruta_al_gestor_de_cartera_con_su_cliente()
    {
        var gestorCartera = Guid.NewGuid();
        var cliente = Empresa.CrearComoCliente("Acme SL", "B12345674", false, null, gestorCartera);
        _clientes.Empresas.Add(cliente);
        _contactos.Agregar(new ContactoWhatsApp(Telefono, cliente.Id));
        var conexion = CrearLinea(ModoAsignacionLinea.PoolInbound, pool: [Guid.NewGuid()]);
        ConfigurarNotificacion([MensajeTexto("wamid.1")]);

        var avisos = await CrearServicio().ProcesarAsync(new EventoWebhook(conexion.Id, "{}"), CancellationToken.None);

        var conversacion = _conversaciones.Conversaciones.Should().ContainSingle().Subject;
        conversacion.Canal.Should().Be(CanalConversacion.WhatsApp);
        conversacion.ClienteId.Should().Be(cliente.Id);
        conversacion.EjecutivoAsignadoId.Should().Be(gestorCartera);
        _whatsApp.EnviosRealizados.Should().BeEmpty("con cliente identificado no hay auto-mensaje de triage");
        avisos.Should().ContainSingle().Which.ConversacionId.Should().Be(conversacion.Id);
    }

    [Fact]
    public async Task Linea_de_gestor_fijo_asigna_a_su_comercial_y_toma_el_cliente_de_la_conexion()
    {
        var comercial = Guid.NewGuid();
        var clienteId = Guid.NewGuid();
        var conexion = CrearLinea(ModoAsignacionLinea.GestorFijo, comercialId: comercial, clienteId: clienteId);
        ConfigurarNotificacion([MensajeTexto("wamid.1")]);

        await CrearServicio().ProcesarAsync(new EventoWebhook(conexion.Id, "{}"), CancellationToken.None);

        var conversacion = _conversaciones.Conversaciones.Should().ContainSingle().Subject;
        conversacion.EjecutivoAsignadoId.Should().Be(comercial);
        conversacion.ClienteId.Should().Be(clienteId);
    }

    [Fact]
    public async Task El_pool_asigna_al_miembro_con_menos_conversaciones_vivas()
    {
        var ocupado = Guid.NewGuid();
        var libre = Guid.NewGuid();
        var conexion = CrearLinea(ModoAsignacionLinea.PoolInbound, pool: [ocupado, libre]);

        var previa = Conversacion.CrearWhatsApp("+34999888777", conexion.Id, null, ocupado);
        _conversaciones.Agregar(previa);

        ConfigurarNotificacion([MensajeTexto("wamid.1")]);

        await CrearServicio().ProcesarAsync(new EventoWebhook(conexion.Id, "{}"), CancellationToken.None);

        _conversaciones.Conversaciones.Should().HaveCount(2);
        var nueva = _conversaciones.Conversaciones.Single(c => c.TelefonoContacto == Telefono);
        nueva.EjecutivoAsignadoId.Should().Be(libre);
    }

    [Fact]
    public async Task Sin_cliente_identificado_envia_el_auto_mensaje_de_triage_y_lo_persiste_como_saliente()
    {
        var conexion = CrearLinea(
            ModoAsignacionLinea.PoolInbound, pool: [Guid.NewGuid()], mensajeAutoTriage: "¿De qué empresa nos escribes?");
        ConfigurarNotificacion([MensajeTexto("wamid.1")]);

        await CrearServicio().ProcesarAsync(new EventoWebhook(conexion.Id, "{}"), CancellationToken.None);

        var conversacion = _conversaciones.Conversaciones.Should().ContainSingle().Subject;
        conversacion.ClienteId.Should().BeNull("queda en la cola de triage");
        _whatsApp.EnviosRealizados.Should().ContainSingle().Which.Texto.Should().Be("¿De qué empresa nos escribes?");

        var saliente = conversacion.Mensajes.Single(m => m.Direccion == DireccionMensaje.Saliente);
        saliente.MensajeExternoId.Should().StartWith("wamid.enviado-");
        saliente.EstadoEntrega.Should().Be(EstadoEntregaMensaje.Enviado);
    }

    /// <summary>Como el acuse de un buzón: no lo ha escrito nadie, así que el contacto sigue esperando respuesta.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task La_respuesta_automatica_se_guarda_como_automatica_y_el_plazo_de_la_conversacion_sigue_corriendo(bool fallaElPrimerRegistro)
    {
        var conexion = CrearLinea(ModoAsignacionLinea.PoolInbound, pool: [Guid.NewGuid()], mensajeAutoTriage: "¿Empresa?");
        var entrante = MensajeTexto("wamid.1") with { FechaUtc = DateTime.UtcNow.AddMinutes(-5) };
        ConfigurarNotificacion([entrante]);

        await CrearServicio(fallaElPrimerRegistro ? new UnitOfWorkFallaAlSegundoGuardadoFalso(_conversaciones) : null)
            .ProcesarAsync(new EventoWebhook(conexion.Id, "{}"), CancellationToken.None);

        var mensajes = _conversaciones.Conversaciones.Should().ContainSingle().Subject.Mensajes;
        mensajes.Single(m => m.Direccion == DireccionMensaje.Saliente).EsAutomatico.Should().BeTrue();
        mensajes.Single(m => m.Direccion == DireccionMensaje.Entrante).EsAutomatico.Should().BeFalse();
        PlazosConversacionService.PrimerEntranteSinRespuesta(mensajes).Should().Be(entrante.FechaUtc);
    }

    [Fact]
    public async Task Un_fallo_del_auto_mensaje_no_pierde_el_mensaje_entrante()
    {
        _whatsApp.FallarEnvios = true;
        var conexion = CrearLinea(ModoAsignacionLinea.PoolInbound, pool: [Guid.NewGuid()], mensajeAutoTriage: "¿Empresa?");
        ConfigurarNotificacion([MensajeTexto("wamid.1")]);

        var evento = new EventoWebhook(conexion.Id, "{}");
        await CrearServicio().ProcesarAsync(evento, CancellationToken.None);

        evento.Estado.Should().Be(EstadoEventoWebhook.Completado);
        _conversaciones.Conversaciones.Should().ContainSingle()
            .Which.Mensajes.Should().ContainSingle(m => m.Direccion == DireccionMensaje.Entrante);
    }

    /// <summary>
    /// Auditoría módulo 6: si el guardado del entrante (con su wamid) falla,
    /// el auto-triage no debe dispararse todavía — sin este orden, un
    /// reintento del evento no vería nada persistido y repetiría el envío
    /// real.
    /// </summary>
    [Fact]
    public async Task Si_falla_el_guardado_previo_al_auto_triage_no_se_envia_el_mensaje_real()
    {
        var conexion = CrearLinea(ModoAsignacionLinea.PoolInbound, pool: [Guid.NewGuid()], mensajeAutoTriage: "¿Empresa?");
        ConfigurarNotificacion([MensajeTexto("wamid.1")]);

        var evento = new EventoWebhook(conexion.Id, "{}");
        await CrearServicio(new UnitOfWorkQueFallaFalso()).ProcesarAsync(evento, CancellationToken.None);

        _whatsApp.EnviosRealizados.Should().BeEmpty("el entrante debe quedar persistido antes de disparar un envío real");
        evento.Estado.Should().Be(EstadoEventoWebhook.Pendiente, "un fallo de guardado se reintenta, no se da por procesado");
        _descarte.VecesDescartado.Should().Be(1, "lo que no se guardó no puede ir en el guardado final");
        _eventos.IntentosAlVolverASeguir.Should().Equal([0], "el evento se sigue de nuevo antes de anotarle el fallo");
        evento.Intentos.Should().Be(1);
    }

    /// <summary>
    /// Auditoría módulo 6, mismo criterio que
    /// ResponderConversacionWhatsAppCommand: si el auto-triage ya salió por
    /// WhatsApp y solo falla el guardado posterior, el evento se admite
    /// como procesado — reintentarlo reenviaría el auto-mensaje duplicado.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Un_fallo_al_registrar_el_auto_triage_ya_enviado_no_hace_fallar_el_evento(bool sinWamid)
    {
        _whatsApp.SinWamid = sinWamid;
        var guardado = new UnitOfWorkFallaAlSegundoGuardadoFalso(_conversaciones);
        var conexion = CrearLinea(ModoAsignacionLinea.PoolInbound, pool: [Guid.NewGuid()], mensajeAutoTriage: "¿Empresa?");
        ConfigurarNotificacion([MensajeTexto("wamid.1")]);

        var evento = new EventoWebhook(conexion.Id, "{}");
        await CrearServicio(guardado).ProcesarAsync(evento, CancellationToken.None);

        _whatsApp.EnviosRealizados.Should().ContainSingle("el auto-mensaje ya salió de verdad por WhatsApp");
        evento.Estado.Should().Be(EstadoEventoWebhook.Completado, "un reintento reenviaría el auto-triage duplicado");
        _descarte.VecesDescartado.Should().Be(1);
        _eventos.IntentosAlVolverASeguir.Should().Equal([0, 0], "al confirmar el entrante y tras el registro que falla");
        guardado.Llamadas.Should().Be(3, "el entrante, el registro que falla y su repetición");
        _conversaciones.Conversaciones.Should().ContainSingle().Which.Mensajes.Where(m => m.Direccion == DireccionMensaje.Saliente)
            .Should().ContainSingle().Which.MensajeExternoId.Should().Be(sinWamid ? null : "wamid.enviado-1");
    }

    private sealed class UnitOfWorkQueFallaFalso : IUnitOfWork
    {
        public Task<int> SaveChangesAsync(CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("Fallo simulado de guardado.");
    }

    private sealed class UnitOfWorkFallaAlSegundoGuardadoFalso(ConversacionRepositorioFalso conversaciones) : IUnitOfWork
    {
        public int Llamadas { get; private set; }

        public async Task<int> SaveChangesAsync(CancellationToken cancellationToken = default)
        {
            Llamadas++;
            if (Llamadas == 2)
                throw new InvalidOperationException("Fallo simulado de guardado.");
            foreach (var conversacion in conversaciones.Conversaciones)
                await conversaciones.ObtenerActualPorIdAsync(conversacion.Id, cancellationToken); // fija qué mensajes constan.
            return 1;
        }
    }

    [Fact]
    public async Task Un_wamid_repetido_se_descarta_por_idempotencia()
    {
        var conexion = CrearLinea(ModoAsignacionLinea.GestorFijo, comercialId: Guid.NewGuid());
        ConfigurarNotificacion([MensajeTexto("wamid.1")]);
        var servicio = CrearServicio();

        await servicio.ProcesarAsync(new EventoWebhook(conexion.Id, "{}"), CancellationToken.None);
        var avisosSegundaVez = await servicio.ProcesarAsync(new EventoWebhook(conexion.Id, "{}"), CancellationToken.None);

        _conversaciones.Conversaciones.Should().ContainSingle()
            .Which.Mensajes.Should().ContainSingle();
        avisosSegundaVez.Should().BeEmpty();
    }

    [Fact]
    public async Task Reutiliza_la_conversacion_abierta_del_mismo_telefono_sin_reenrutar()
    {
        var gestorOriginal = Guid.NewGuid();
        var conexion = CrearLinea(ModoAsignacionLinea.GestorFijo, comercialId: Guid.NewGuid());
        var existente = Conversacion.CrearWhatsApp(Telefono, conexion.Id, null, gestorOriginal);
        existente.AgregarMensaje(DireccionMensaje.Entrante, CanalConversacion.WhatsApp, Telefono, "Primero", mensajeExternoId: "wamid.0");
        _conversaciones.Agregar(existente);
        ConfigurarNotificacion([MensajeTexto("wamid.1", "Segundo")]);

        await CrearServicio().ProcesarAsync(new EventoWebhook(conexion.Id, "{}"), CancellationToken.None);

        _conversaciones.Conversaciones.Should().ContainSingle();
        existente.Mensajes.Should().HaveCount(2);
        existente.EjecutivoAsignadoId.Should().Be(gestorOriginal);
    }

    [Fact]
    public async Task Los_statuses_actualizan_el_estado_de_entrega_del_mensaje_saliente()
    {
        var conexion = CrearLinea(ModoAsignacionLinea.GestorFijo, comercialId: Guid.NewGuid());
        var conversacion = Conversacion.CrearWhatsApp(Telefono, conexion.Id, null, Guid.NewGuid());
        var saliente = conversacion.AgregarMensaje(DireccionMensaje.Saliente, CanalConversacion.WhatsApp, "+34686543364", "Respuesta", mensajeExternoId: "wamid.out");
        saliente.ActualizarEstadoEntrega(EstadoEntregaMensaje.Enviado);
        _conversaciones.Agregar(conversacion);
        ConfigurarNotificacion(estados:
        [
            new EstadoMensajeWhatsAppDto("wamid.out", "delivered", null),
            new EstadoMensajeWhatsAppDto("wamid.out", "read", null),
            new EstadoMensajeWhatsAppDto("wamid.desconocido", "failed", "no existe"),
        ]);

        var avisos = await CrearServicio().ProcesarAsync(new EventoWebhook(conexion.Id, "{}"), CancellationToken.None);

        saliente.EstadoEntrega.Should().Be(EstadoEntregaMensaje.Leido);
        avisos.Should().BeEmpty("un status no es un mensaje nuevo");
    }

    [Fact]
    public async Task Una_imagen_descarga_el_media_al_almacenamiento()
    {
        _whatsApp.MediaADevolver = new MediaDescargadoWhatsAppDto([1, 2, 3], "image/jpeg");
        var conexion = CrearLinea(ModoAsignacionLinea.GestorFijo, comercialId: Guid.NewGuid());
        ConfigurarNotificacion([
            new MensajeEntranteWhatsAppDto(
                "wamid.img", Telefono, "Chris", "image", null, "media-1", null, "image/jpeg", DateTime.UtcNow),
        ]);

        await CrearServicio().ProcesarAsync(new EventoWebhook(conexion.Id, "{}"), CancellationToken.None);

        var mensaje = _conversaciones.Conversaciones.Single().Mensajes.Single();
        mensaje.CuerpoHtml.Should().Be("[Imagen]");
        var adjunto = mensaje.Adjuntos.Should().ContainSingle().Subject;
        adjunto.TipoContenido.Should().Be("image/jpeg");
        adjunto.FechaIngestaUtc.Should().BeCloseTo(DateTime.UtcNow, TimeSpan.FromMinutes(1), "la ventana de la lectura por Vega se mide con la hora de ingesta (DN-K)");
    }

    [Theory]
    [InlineData("Integraciones.WhatsApp.ErrorMedia", EstadoEventoWebhook.Completado)]
    [InlineData(CodigosErrorWhatsApp.ErrorRed, EstadoEventoWebhook.Pendiente)]
    public async Task El_registro_de_un_adjunto_sin_descargar_identifica_el_mensaje_por_su_Id_propio(string codigo, EstadoEventoWebhook final)
    {
        const string wamid = "wamid.prueba-registro";
        _whatsApp.CodigoErrorMedia = codigo;
        var registro = new RegistroQueCapturaTodo<IngestaWebhookWhatsAppService>();
        var conexion = CrearLinea(ModoAsignacionLinea.GestorFijo, comercialId: Guid.NewGuid());
        ConfigurarNotificacion([
            new MensajeEntranteWhatsAppDto(
                wamid, Telefono, "Chris", "image", null, "media-1", null, "image/jpeg", DateTime.UtcNow),
        ]);
        var evento = new EventoWebhook(conexion.Id, "{}");

        await CrearServicio(registro: registro).ProcesarAsync(evento, CancellationToken.None);

        evento.Estado.Should().Be(final);
        var textos = registro.Entradas.Select(e => e.Contenido).ToList();
        textos.Should().NotContain(t => t.Contains(wamid));
        var aviso = textos.Should().ContainSingle(t => t.Contains("media-1")).Subject;
        aviso.Should().Contain(evento.Id.ToString(), "si el mensaje no queda guardado, se sigue por su evento");
        if (final == EstadoEventoWebhook.Completado)
            aviso.Should().Contain(_conversaciones.Conversaciones.Single().Mensajes.Single().Id.ToString());
    }

    [Theory]
    [MemberData(nameof(NombresDeAdjuntoRecibidos.Casos), MemberType = typeof(NombresDeAdjuntoRecibidos))]
    public async Task Un_documento_de_nombre_que_no_se_puede_guardar_se_conserva_con_el_nombre_normalizado(string recibido, string esperado)
    {
        _whatsApp.MediaADevolver = new MediaDescargadoWhatsAppDto([1, 2, 3], "application/pdf");
        var conexion = CrearLinea(ModoAsignacionLinea.GestorFijo, comercialId: Guid.NewGuid());
        ConfigurarNotificacion([
            new MensajeEntranteWhatsAppDto(
                "wamid.doc", Telefono, "Chris", "document", null, "media-1", recibido, "application/pdf", DateTime.UtcNow),
        ]);
        var servicio = CrearServicio();
        var evento = new EventoWebhook(conexion.Id, "{}");

        await servicio.ProcesarAsync(evento, CancellationToken.None);

        evento.Estado.Should().Be(EstadoEventoWebhook.Completado);
        var adjunto = _conversaciones.Conversaciones.Single().Mensajes.Single().Adjuntos.Should().ContainSingle().Subject;
        adjunto.NombreArchivo.Should().Be(esperado);
        adjunto.TipoContenido.Should().Be("application/pdf");
        adjunto.TamanoBytes.Should().Be(3);
        adjunto.FechaIngestaUtc.Should().NotBeNull();
        servicio.ArchivosGuardados.Should().ContainSingle().Which.Should().Be(adjunto.ArchivoUrl);
        adjunto.ArchivoUrl.Should().EndWith(esperado, "el almacén saca la extensión de su clave del mismo nombre normalizado");
    }

    [Theory]
    [MemberData(nameof(NombresDeAdjuntoRecibidos.TiposInvalidos), MemberType = typeof(NombresDeAdjuntoRecibidos))]
    public async Task Un_documento_con_un_tipo_de_contenido_que_no_se_puede_guardar_se_conserva_como_archivo_desconocido(string tipo)
    {
        var adjunto = (await IngerirDocumentoAsync("informe.pdf", tipo, tipoDescargado: tipo)).Adjuntos.Should().ContainSingle().Subject;

        adjunto.NombreArchivo.Should().Be("informe.pdf");
        adjunto.TipoContenido.Should().Be("application/octet-stream");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  ")]
    [InlineData("application/\0pdf")]
    public async Task Un_documento_sin_un_tipo_valido_en_el_mensaje_se_queda_con_el_de_la_descarga(string? tipo)
    {
        var mensaje = await IngerirDocumentoAsync("informe.pdf", tipo, tipoDescargado: "application/pdf");

        mensaje.Adjuntos.Should().ContainSingle().Which.TipoContenido.Should().Be("application/pdf");
    }

    [Fact]
    public async Task El_tipo_valido_del_mensaje_manda_sobre_el_de_la_descarga_aunque_sea_el_de_un_archivo_desconocido()
    {
        var mensaje = await IngerirDocumentoAsync("informe.pdf", "application/octet-stream", tipoDescargado: "application/pdf");

        mensaje.Adjuntos.Should().ContainSingle().Which.TipoContenido.Should().Be("application/octet-stream");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public async Task Un_documento_con_el_nombre_en_blanco_se_guarda_como_uno_sin_nombre(string? nombre)
    {
        var mensaje = await IngerirDocumentoAsync(nombre, "application/pdf", tipoDescargado: "application/pdf");

        mensaje.CuerpoHtml.Should().Be("[Documento]");
        mensaje.Adjuntos.Should().ContainSingle().Which.NombreArchivo.Should().StartWith("whatsapp-document-").And.EndWith(".pdf");
    }

    [Fact]
    public async Task El_cuerpo_de_un_documento_sin_texto_no_lleva_el_caracter_nulo_del_nombre()
    {
        (await IngerirDocumentoAsync("infor\0me.pdf", "application/pdf", tipoDescargado: "application/pdf"))
            .CuerpoHtml.Should().Be("[Documento: infor\uFFFDme.pdf]");
    }

    [Fact]
    public async Task El_texto_de_un_documento_no_lleva_el_caracter_nulo()
    {
        (await IngerirDocumentoAsync("informe.pdf", "application/pdf", tipoDescargado: "application/pdf", texto: "Ho\0la"))
            .CuerpoHtml.Should().Be("Ho\uFFFDla");
    }

    private async Task<Mensaje> IngerirDocumentoAsync(string? nombre, string? tipo, string tipoDescargado, string? texto = null)
    {
        _whatsApp.MediaADevolver = new MediaDescargadoWhatsAppDto([1, 2, 3], tipoDescargado);
        var conexion = CrearLinea(ModoAsignacionLinea.GestorFijo, comercialId: Guid.NewGuid());
        ConfigurarNotificacion([
            new MensajeEntranteWhatsAppDto("wamid.doc", Telefono, "Chris", "document", texto, "media-1", nombre, tipo, DateTime.UtcNow),
        ]);
        var evento = new EventoWebhook(conexion.Id, "{}");

        await CrearServicio().ProcesarAsync(evento, CancellationToken.None);

        evento.Estado.Should().Be(EstadoEventoWebhook.Completado);
        return _conversaciones.Conversaciones.Single().Mensajes.Single();
    }

    [Fact]
    public async Task Registra_en_ArchivosGuardados_el_media_descargado_para_poder_compensarlo_si_falla_el_guardado()
    {
        _whatsApp.MediaADevolver = new MediaDescargadoWhatsAppDto([1, 2, 3], "image/jpeg");
        var conexion = CrearLinea(ModoAsignacionLinea.GestorFijo, comercialId: Guid.NewGuid());
        ConfigurarNotificacion([
            new MensajeEntranteWhatsAppDto(
                "wamid.img", Telefono, "Chris", "image", null, "media-1", null, "image/jpeg", DateTime.UtcNow),
        ]);
        var servicio = CrearServicio();

        await servicio.ProcesarAsync(new EventoWebhook(conexion.Id, "{}"), CancellationToken.None);

        var mensaje = _conversaciones.Conversaciones.Single().Mensajes.Single();
        servicio.ArchivosGuardados.Should().ContainSingle().Which.Should().Be(mensaje.Adjuntos.Single().ArchivoUrl);
    }

    [Fact]
    public async Task Una_conexion_deshabilitada_descarta_el_evento_sin_reintentos()
    {
        var conexion = CrearLinea(ModoAsignacionLinea.GestorFijo, comercialId: Guid.NewGuid());
        conexion.Deshabilitar();
        ConfigurarNotificacion([MensajeTexto("wamid.1")]);

        var evento = new EventoWebhook(conexion.Id, "{}");
        await CrearServicio().ProcesarAsync(evento, CancellationToken.None);

        evento.Estado.Should().Be(EstadoEventoWebhook.Completado);
        _conversaciones.Conversaciones.Should().BeEmpty();
    }
}
