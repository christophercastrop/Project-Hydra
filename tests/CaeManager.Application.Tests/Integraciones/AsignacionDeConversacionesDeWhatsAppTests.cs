using CaeManager.Application.Clientes;
using CaeManager.Application.Integraciones;
using CaeManager.Application.Tests.Clientes;
using CaeManager.Application.Tests.Common;
using CaeManager.Application.Tests.Comunicaciones;
using CaeManager.Domain.Comunicaciones;
using CaeManager.Domain.Empresas;
using CaeManager.Domain.Integraciones;
using CaeManager.Domain.Operaciones;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using Xunit;

namespace CaeManager.Application.Tests.Integraciones;

/// <summary>
/// A quién se asigna una conversación nueva de WhatsApp: solo a quien puede atender al Cliente empresarial de esa conversación,
/// con la regla real de <see cref="ResponsableBuzonElegible"/>, que es la misma del correo, y si no se conoce, solo a quien ve la
/// cola de triaje. Quien no puede se descarta y se
/// sigue con el siguiente; si no queda nadie, la conversación entra sin asignar y el mensaje no se pierde.
/// </summary>
public class AsignacionDeConversacionesDeWhatsAppTests
{
    private const string Telefono = "+34600111222";
    private const string PhoneNumberId = "111222333";

    private static readonly DestinoCartera Desactivada = new(false, "Administrador", null, false);
    private static readonly DestinoCartera SinRolDeGestion = new(true, "Consulta", null, false);

    private readonly Guid _tenant = Guid.NewGuid();
    private readonly ConexionIntegracionRepositorioFalso _conexiones = new();
    private readonly LineaWhatsAppRepositorioFalso _lineas = new();
    private readonly ConversacionRepositorioFalso _conversaciones = new() { LoAgregadoQuedaPendiente = true };
    private readonly ContactoWhatsAppRepositorioFalso _contactos = new();
    private readonly EmpresaRepositorioFalso _empresas = new();
    private readonly CuentasActivasSalvo _cuentas = new();
    private readonly AlertaCriticaServiceFalso _alertas = new();
    private readonly Registro _registro = new();
    private readonly BloqueoDeCuentaFalso _bloqueo = new();
    private readonly TransaccionDeComandoFalsa _transaccion = new();
    private OperacionesEnMemoria _operaciones = new([], []);
    private Empresa[] _clientesEmpresarialesDelTenant = [];

    [Theory]
    [InlineData("no alcanzable")]
    [InlineData("desactivada")]
    [InlineData("sin rol de gestión")]
    public async Task Una_linea_cuyo_Gestor_CAE_fijo_no_puede_atender_deja_la_conversacion_sin_asignar(string caso)
    {
        var fijo = Guid.NewGuid();
        _cuentas.Distintas[fijo] = caso switch { "desactivada" => Desactivada, "sin rol de gestión" => SinRolDeGestion, _ => null };

        var conversacion = await IngerirAsync(Linea(ModoAsignacionLinea.GestorFijo, fijo));

        conversacion.EjecutivoAsignadoId.Should().BeNull();
        conversacion.Mensajes.Should().ContainSingle(m => m.Direccion == DireccionMensaje.Entrante, "el mensaje entra igual");
        _registro.Avisos.Should().ContainSingle(a => a.Contains(fijo.ToString()), "alguien tiene que poder saber por qué quedó sin asignar");
    }

    [Fact]
    public async Task El_grupo_descarta_a_quien_no_puede_atender_y_sigue_por_carga_con_el_siguiente()
    {
        var (desactivado, siguiente, masOcupado) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        _cuentas.Distintas[desactivado] = Desactivada;
        var conexion = Linea(ModoAsignacionLinea.PoolInbound, grupo: [desactivado, masOcupado, siguiente]);
        ConCarga(conexion, siguiente, 1);
        ConCarga(conexion, masOcupado, 2);

        (await IngerirAsync(conexion)).EjecutivoAsignadoId.Should().Be(siguiente);
    }

    [Fact]
    public async Task Un_grupo_en_el_que_nadie_puede_atender_deja_la_conversacion_sin_asignar()
    {
        Guid[] grupo = [Guid.NewGuid(), Guid.NewGuid()];
        _cuentas.Distintas[grupo[0]] = null;
        _cuentas.Distintas[grupo[1]] = SinRolDeGestion;

        var conversacion = await IngerirAsync(Linea(ModoAsignacionLinea.PoolInbound, grupo: grupo));

        conversacion.EjecutivoAsignadoId.Should().BeNull();
        conversacion.Mensajes.Should().ContainSingle();
        foreach (var miembro in grupo)
            _registro.Avisos.Should().ContainSingle(a => a.Contains(miembro.ToString()));
    }

    [Theory]
    [InlineData(ModoAsignacionLinea.GestorFijo)]
    [InlineData(ModoAsignacionLinea.PoolInbound)]
    public async Task Si_el_Gestor_CAE_de_referencia_del_Cliente_empresarial_no_puede_atender_decide_la_linea(ModoAsignacionLinea modo)
    {
        var (deReferencia, deLaLinea) = (Guid.NewGuid(), Guid.NewGuid());
        _cuentas.Distintas[deReferencia] = Desactivada;
        var cliente = ContactoDe("Acme SL", "B12345674", deReferencia);

        var conversacion = await IngerirAsync(Linea(modo, deLaLinea, [deLaLinea]));

        conversacion.EjecutivoAsignadoId.Should().Be(deLaLinea);
        conversacion.ClienteId.Should().Be(cliente.Id, "descartar a la persona no cambia de quién es la conversación");
    }

    /// <summary>La línea está dedicada a un Cliente empresarial y escribe el contacto conocido de otro.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Con_contacto_conocido_cuenta_el_acceso_a_su_Cliente_empresarial_y_no_al_de_la_conexion(bool alcanzaAlDelContacto)
    {
        var gestor = Guid.NewGuid();
        _cuentas.Distintas[gestor] = new DestinoCartera(true, "GestorCae", null, false, _tenant);
        _operaciones = ResponsableBuzonElegibleDePrueba.CarteraUniversal(_tenant, gestor);
        var delContacto = ContactoDe("Acme SL", "B12345674", gestorId: null);
        var deLaConexion = ResponsableBuzonElegibleDePrueba.ClienteEmpresarial();
        _clientesEmpresarialesDelTenant = [alcanzaAlDelContacto ? delContacto : deLaConexion];

        var conversacion = await IngerirAsync(Linea(ModoAsignacionLinea.GestorFijo, gestor, clienteEmpresarial: deLaConexion.Id));

        conversacion.ClienteId.Should().Be(delContacto.Id);
        conversacion.EjecutivoAsignadoId.Should().Be(alcanzaAlDelContacto ? gestor : null);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Sin_contacto_conocido_cuenta_el_acceso_al_Cliente_empresarial_de_la_conexion(bool conCartera)
    {
        var gestor = Guid.NewGuid();
        _cuentas.Distintas[gestor] = new DestinoCartera(true, "GestorCae", null, false, _tenant);
        if (conCartera) _operaciones = ResponsableBuzonElegibleDePrueba.CarteraUniversal(_tenant, gestor);
        var deLaConexion = ResponsableBuzonElegibleDePrueba.ClienteEmpresarial();
        _clientesEmpresarialesDelTenant = [deLaConexion];

        var conversacion = await IngerirAsync(Linea(ModoAsignacionLinea.GestorFijo, gestor, clienteEmpresarial: deLaConexion.Id));

        conversacion.EjecutivoAsignadoId.Should().Be(conCartera ? gestor : null);
    }

    /// <summary>Sin Cliente empresarial la conversación va a la cola de triaje, que solo ve quien alcanza el Tenant entero.</summary>
    [Theory]
    [InlineData("sin cartera", false)]
    [InlineData("un solo Cliente empresarial", false)]
    [InlineData("el Tenant entero", true)]
    public async Task Sin_Cliente_empresarial_solo_se_asigna_a_un_Gestor_CAE_que_alcanza_el_Tenant_entero(string cartera, bool seAsigna)
    {
        var gestor = Guid.NewGuid();
        CuentaDeGestorCae(gestor, cartera);

        (await IngerirAsync(Linea(ModoAsignacionLinea.GestorFijo, gestor))).EjecutivoAsignadoId.Should().Be(seAsigna ? gestor : null);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Sin_Cliente_empresarial_el_grupo_sigue_hasta_quien_ve_la_cola_de_triaje(bool hayQuienLaVe)
    {
        var (sinCartera, conCartera) = (Guid.NewGuid(), Guid.NewGuid());
        CuentaDeGestorCae(conCartera, hayQuienLaVe ? "el Tenant entero" : "un solo Cliente empresarial");
        _cuentas.Distintas[sinCartera] = new DestinoCartera(true, "GestorCae", null, false, _tenant);
        var conexion = Linea(ModoAsignacionLinea.PoolInbound, grupo: [sinCartera, conCartera]);
        ConCarga(conexion, conCartera, 1);

        var conversacion = await IngerirAsync(conexion);

        conversacion.EjecutivoAsignadoId.Should().Be(hayQuienLaVe ? conCartera : null);
        conversacion.Mensajes.Should().ContainSingle("el mensaje entra igual");
    }

    /// <summary>Un evento que ya falló guarda cada mensaje por separado, y en el último intento reduce lo que hace con él.</summary>
    [Theory]
    [InlineData(1)]
    [InlineData(EventoWebhook.MaximoIntentos - 1)]
    public async Task Al_reintentar_un_evento_se_asigna_con_la_misma_regla(int fallosPrevios)
    {
        var (desactivado, siguiente) = (Guid.NewGuid(), Guid.NewGuid());
        _cuentas.Distintas[desactivado] = Desactivada;
        var conexion = Linea(ModoAsignacionLinea.PoolInbound, grupo: [desactivado, siguiente]);
        ConCarga(conexion, siguiente, 1);

        (await IngerirAsync(conexion, fallosPrevios)).EjecutivoAsignadoId.Should().Be(siguiente);
    }

    /// <summary>No poder leer las cuentas no es que nadie pueda atender: el evento queda para reintentarse y entonces se asigna.</summary>
    [Fact]
    public async Task Si_no_se_pueden_leer_las_cuentas_el_evento_se_reintenta_y_no_entra_sin_asignar()
    {
        var gestor = Guid.NewGuid();
        var conexion = Linea(ModoAsignacionLinea.GestorFijo, gestor);
        var evento = new EventoWebhook(conexion.Id, "{}");
        _cuentas.FalloAlLeer = new InvalidOperationException("Corte de la base de datos.");

        await CrearServicio(ConUnMensaje()).ProcesarAsync(evento, CancellationToken.None);

        evento.Intentos.Should().Be(1);
        evento.Estado.Should().Be(EstadoEventoWebhook.Pendiente);
        _conversaciones.Conversaciones.Should().BeEmpty();

        _cuentas.FalloAlLeer = null;
        await CrearServicio(ConUnMensaje()).ProcesarAsync(evento, CancellationToken.None);

        _conversaciones.Conversaciones.Should().ContainSingle().Which.EjecutivoAsignadoId.Should().Be(gestor);
    }

    /// <summary>La conversación conserva el Cliente empresarial del contacto y queda constancia de la asignación pendiente.</summary>
    [Fact]
    public async Task Si_tampoco_en_el_ultimo_intento_se_pueden_leer_las_cuentas_el_mensaje_entra_sin_asignar()
    {
        var cliente = ContactoDe("Acme SL", "B12345674", gestorId: Guid.NewGuid());
        var conexion = Linea(ModoAsignacionLinea.GestorFijo, Guid.NewGuid());
        var evento = ConFallosPrevios(conexion, EventoWebhook.MaximoIntentos - 1);
        _cuentas.FalloAlLeer = new InvalidOperationException("Corte de la base de datos.");

        await CrearServicio(ConUnMensaje()).ProcesarAsync(evento, CancellationToken.None);

        evento.Estado.Should().Be(EstadoEventoWebhook.Completado);
        var conversacion = _conversaciones.Conversaciones.Should().ContainSingle().Subject;
        conversacion.EjecutivoAsignadoId.Should().BeNull();
        conversacion.ClienteId.Should().Be(cliente.Id);
        conversacion.Mensajes.Should().ContainSingle();
        _registro.Errores.Should().ContainSingle(e => e.Contains("sin asignar") && e.Contains(evento.Id.ToString()));
    }

    [Fact]
    public async Task En_el_ultimo_intento_el_documento_sin_asignar_se_guarda_se_analiza_y_recibe_la_respuesta_de_triaje()
    {
        var conexion = Linea(ModoAsignacionLinea.PoolInbound, grupo: [Guid.NewGuid()]);
        _lineas.Lineas.Single().EstablecerMensajeAutoTriage("¿De qué empresa nos escribes?");
        var evento = ConFallosPrevios(conexion, EventoWebhook.MaximoIntentos - 1);
        _cuentas.FalloAlLeer = new InvalidOperationException("Directorio no disponible.");
        var whatsApp = new WhatsAppCloudApiClientFalso
        {
            NotificacionADevolver = new NotificacionWhatsAppDto(PhoneNumberId,
                [new MensajeEntranteWhatsAppDto("wamid.doc", Telefono, "Contacto", "document", null,
                    "media-1", "informe.pdf", "application/pdf", DateTime.UtcNow)], []),
            MediaADevolver = new MediaDescargadoWhatsAppDto([1, 2, 3], "application/pdf"),
        };
        var servicio = CrearServicio(whatsApp);

        var avisos = await servicio.ProcesarAsync(evento, CancellationToken.None);

        var conversacion = _conversaciones.Conversaciones.Should().ContainSingle().Subject;
        conversacion.EjecutivoAsignadoId.Should().BeNull();
        var entrante = conversacion.Mensajes.Single(m => m.Direccion == DireccionMensaje.Entrante);
        var adjunto = entrante.Adjuntos.Should().ContainSingle().Subject;
        adjunto.NombreArchivo.Should().Be("informe.pdf");
        servicio.ArchivosGuardados.Should().ContainSingle().Which.Should().Be(adjunto.ArchivoUrl);
        _alertas.Mensajes.Should().ContainSingle().Which.Should().BeSameAs(entrante);
        whatsApp.EnviosRealizados.Should().ContainSingle().Which.Texto.Should().Be("¿De qué empresa nos escribes?");
        conversacion.Mensajes.Single(m => m.Direccion == DireccionMensaje.Saliente).EsAutomatico.Should().BeTrue();
        avisos.Should().ContainSingle().Which.ConversacionId.Should().Be(conversacion.Id);
        evento.Estado.Should().Be(EstadoEventoWebhook.Completado);
    }

    /// <summary>
    /// Entre elegir a alguien y guardar se descarga y se analiza el mensaje. Lo que vale es si puede atenderla al guardar, con su
    /// acceso ya retenido, también si el evento viene de fallar.
    /// </summary>
    [Theory]
    [InlineData(true, 0)]
    [InlineData(false, 0)]
    [InlineData(true, 1)]
    [InlineData(false, EventoWebhook.MaximoIntentos - 1)]
    public async Task Si_la_persona_elegida_deja_de_poder_atender_antes_de_guardar_se_asigna_a_la_siguiente_o_a_nadie(
        bool hayOtra, int fallosPrevios)
    {
        var (elegida, otra) = (Guid.NewGuid(), Guid.NewGuid());
        var conexion = Linea(ModoAsignacionLinea.PoolInbound, grupo: hayOtra ? [elegida, otra] : [elegida]);
        ConCarga(conexion, otra, 1);
        _bloqueo.AntesDeRetener = cuenta =>
        {
            if (cuenta == elegida)
                _cuentas.Distintas[elegida] = Desactivada;
        };

        var conversacion = await IngerirAsync(conexion, fallosPrevios);

        conversacion.EjecutivoAsignadoId.Should().Be(hayOtra ? otra : null);
        conversacion.Mensajes.Should().ContainSingle("el mensaje entra igual");
        _bloqueo.Retenidas.Select(r => r.Usuario).Should().Equal(hayOtra ? [elegida, otra] : [elegida]);
        _transaccion.Confirmadas.Should().Be(1);
        _registro.Avisos.Should().ContainSingle(a => a.Contains(elegida.ToString()));
    }

    /// <summary>Sin poder confirmarlo no se asigna a nadie a ciegas: el evento se reintenta, y solo en el último intento entra sin asignar, entero.</summary>
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(EventoWebhook.MaximoIntentos - 1)]
    public async Task Si_el_acceso_de_la_persona_elegida_esta_cambiando_el_evento_se_reintenta_y_en_el_ultimo_intento_entra_sin_asignar(int fallosPrevios)
    {
        var conexion = Linea(ModoAsignacionLinea.GestorFijo, Guid.NewGuid());
        var evento = ConFallosPrevios(conexion, fallosPrevios);
        _bloqueo.CambioEnCurso = true;
        _transaccion.AlDeshacer = _conversaciones.Conversaciones.Clear;
        var whatsApp = new WhatsAppCloudApiClientFalso
        {
            NotificacionADevolver = new NotificacionWhatsAppDto(PhoneNumberId,
                [new MensajeEntranteWhatsAppDto("wamid.doc", Telefono, "Contacto", "document", null,
                    "media-1", "informe.pdf", "application/pdf", DateTime.UtcNow)], []),
            MediaADevolver = new MediaDescargadoWhatsAppDto([1, 2, 3], "application/pdf"),
        };

        var avisos = await CrearServicio(whatsApp).ProcesarAsync(evento, CancellationToken.None);

        _transaccion.Confirmadas.Should().Be(0);
        if (fallosPrevios < EventoWebhook.MaximoIntentos - 1)
        {
            evento.Estado.Should().Be(EstadoEventoWebhook.Pendiente);
            evento.Intentos.Should().Be(fallosPrevios + 1);
            avisos.Should().BeEmpty();
            _conversaciones.Conversaciones.Should().BeEmpty();
            return;
        }

        evento.Estado.Should().Be(EstadoEventoWebhook.Completado);
        avisos.Should().ContainSingle();
        var conversacion = _conversaciones.Conversaciones.Should().ContainSingle().Subject;
        conversacion.Id.Should().Be(avisos[0].ConversacionId);
        conversacion.EjecutivoAsignadoId.Should().BeNull();
        conversacion.Mensajes.Should().ContainSingle().Which.Adjuntos.Should().ContainSingle("el documento no se pierde");
        _registro.Errores.Should().ContainSingle(e => e.Contains("sin asignar") && e.Contains(evento.Id.ToString()));
    }

    /// <summary>Un lote que se quedó a medias: lo ya guardado conserva su asignación y lo que falta se asigna con la misma regla.</summary>
    [Fact]
    public async Task Al_retomar_un_lote_a_medias_solo_se_asigna_lo_que_faltaba()
    {
        const string otroTelefono = "+34600111333";
        var (deReferencia, deLaLinea) = (Guid.NewGuid(), Guid.NewGuid());
        ContactoDe("Acme SL", "B12345674", deReferencia);
        var evento = ConFallosPrevios(Linea(ModoAsignacionLinea.GestorFijo, deLaLinea), 1);
        (_cuentas.FalloAlLeer, _cuentas.SoloFallaAlLeer) = (new InvalidOperationException("Corte de la base de datos."), deLaLinea);

        await CrearServicio(ConMensajesDe(Telefono, otroTelefono)).ProcesarAsync(evento, CancellationToken.None);

        evento.Estado.Should().Be(EstadoEventoWebhook.Pendiente);
        _conversaciones.Conversaciones.Should().ContainSingle().Which.EjecutivoAsignadoId.Should().Be(deReferencia);

        _cuentas.FalloAlLeer = null;
        _cuentas.Distintas[deReferencia] = Desactivada;
        await CrearServicio(ConMensajesDe(Telefono, otroTelefono)).ProcesarAsync(evento, CancellationToken.None);

        evento.Estado.Should().Be(EstadoEventoWebhook.Completado);
        _conversaciones.Conversaciones.Select(c => (c.TelefonoContacto, c.EjecutivoAsignadoId, c.Mensajes.Count))
            .Should().BeEquivalentTo([(Telefono, (Guid?)deReferencia, 1), (otroTelefono, (Guid?)deLaLinea, 1)]);
    }

    private static WhatsAppCloudApiClientFalso ConUnMensaje() => ConMensajesDe(Telefono);

    private static WhatsAppCloudApiClientFalso ConMensajesDe(params string[] telefonos) => new()
    {
        NotificacionADevolver = new NotificacionWhatsAppDto(
            PhoneNumberId,
            telefonos.Select((t, i) => new MensajeEntranteWhatsAppDto(
                $"wamid.{i + 1}", t, "Contacto", "text", "Hola", null, null, null, DateTime.UtcNow)).ToList(),
            []),
    };

    private static EventoWebhook ConFallosPrevios(ConexionIntegracion conexion, int fallosPrevios)
    {
        var evento = new EventoWebhook(conexion.Id, "{}");
        for (var i = 0; i < fallosPrevios; i++) evento.RegistrarFallo("Corte de la base de datos.");
        evento.Intentos.Should().Be(fallosPrevios, "control del instrumento");
        return evento;
    }

    /// <summary>
    /// Un Gestor CAE con esa Asignación de Cartera. La de un solo Cliente empresarial es la de un Operador CAE externo cuya
    /// operación está acotada a él: una cartera propia del Tenant siempre lo cubre entero.
    /// </summary>
    private void CuentaDeGestorCae(Guid gestor, string cartera)
    {
        _cuentas.Distintas[gestor] = new DestinoCartera(true, "GestorCae", null, false, _tenant);
        if (cartera == "el Tenant entero")
            _operaciones = ResponsableBuzonElegibleDePrueba.CarteraUniversal(_tenant, gestor);
        if (cartera != "un solo Cliente empresarial")
            return;

        var (operador, ahora) = (Guid.NewGuid(), DateTime.UtcNow);
        var acotada = ResponsableBuzonElegibleDePrueba.Vigente(AsignacionOperacion.Externa(
            _tenant, operador, ServicioCae.Outbound, AmbitoAsignacion.DeRelacionCliente(Guid.NewGuid()), ahora.AddDays(-30), null, ahora));
        _operaciones = new([acotada], [ResponsableBuzonElegibleDePrueba.Vigente(AsignacionCartera.Externa(
            acotada, gestor, "GestorCae", AmbitoAsignacion.Universal, ahora.AddDays(-10), null, ahora))]);
        _cuentas.Distintas[gestor] = new DestinoCartera(true, "GestorCae", null, true, operador, "GestorCae");
    }

    private IngestaWebhookWhatsAppService CrearServicio(WhatsAppCloudApiClientFalso whatsApp)
    {
        var elegibilidad = ResponsableBuzonElegibleDePrueba.ConCuentas(
            _cuentas, _operaciones, _tenant, ResponsableBuzonElegibleDePrueba.EmpresasDelTenant(_clientesEmpresarialesDelTenant));
        return new(_conexiones, _lineas, _conversaciones, _contactos, _empresas, whatsApp,
            new FileStorageServiceFalso(), new UnitOfWorkFalso(), _alertas, _registro,
            new IntencionConversacionServiceFalso(), new DescarteCambiosPendientesFalso(_conversaciones), new EventoWebhookRepositorioFalso(),
            elegibilidad, ResponsableBuzonElegibleDePrueba.Reteniendo(_cuentas, elegibilidad, _bloqueo), _transaccion);
    }

    /// <summary>Ingiere un mensaje del teléfono y devuelve la conversación nueva a la que fue.</summary>
    private async Task<Conversacion> IngerirAsync(ConexionIntegracion conexion, int fallosPrevios = 0)
    {
        var evento = ConFallosPrevios(conexion, fallosPrevios);

        await CrearServicio(ConUnMensaje()).ProcesarAsync(evento, CancellationToken.None);

        evento.Estado.Should().Be(EstadoEventoWebhook.Completado, "descartar a alguien no es un fallo de la ingesta");
        return _conversaciones.Conversaciones.Single(c => c.TelefonoContacto == Telefono);
    }

    private ConexionIntegracion Linea(
        ModoAsignacionLinea modo, Guid? gestorFijo = null, IReadOnlyList<Guid>? grupo = null, Guid? clienteEmpresarial = null)
    {
        var conexion = new ConexionIntegracion("+34600000001", "Línea de prueba", clienteEmpresarial, ProveedorIntegracion.WhatsApp);
        var linea = new LineaWhatsApp(conexion.Id, PhoneNumberId, "waba-1", "+34600000001", "token", modo,
            modo == ModoAsignacionLinea.GestorFijo ? gestorFijo : null);
        if (modo == ModoAsignacionLinea.PoolInbound) linea.ReemplazarMiembrosPool(grupo ?? []);
        _conexiones.Agregar(conexion);
        _lineas.Agregar(linea);
        return conexion;
    }

    private Empresa ContactoDe(string nombre, string cif, Guid? gestorId)
    {
        var cliente = Empresa.CrearComoCliente(nombre, cif, false, null, gestorId);
        _empresas.Empresas.Add(cliente);
        _contactos.Agregar(new ContactoWhatsApp(Telefono, cliente.Id));
        return cliente;
    }

    private void ConCarga(ConexionIntegracion conexion, Guid usuario, int vivas)
    {
        for (var i = 0; i < vivas; i++)
            _conversaciones.Agregar(Conversacion.CrearWhatsApp($"+3499988877{_conversaciones.Conversaciones.Count}", conexion.Id, null, usuario));
    }

    private sealed class Registro : ILogger<IngestaWebhookWhatsAppService>
    {
        public List<string> Avisos { get; } = [];
        public List<string> Errores { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel == LogLevel.Warning) Avisos.Add(formatter(state, exception));
            if (logLevel == LogLevel.Error) Errores.Add(formatter(state, exception));
        }
    }
}
