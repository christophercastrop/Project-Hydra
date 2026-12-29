using CaeManager.Application.Comercial.LineaOutbound;
using CaeManager.Application.Common;
using CaeManager.Application.Comunicaciones;
using CaeManager.Application.Comunicaciones.Commands.AprobarRecordatorioConversacion;
using CaeManager.Application.Comunicaciones.Commands.MigrarConversacionACorreo;
using CaeManager.Application.Comunicaciones.Commands.ResponderConversacion;
using CaeManager.Application.Comunicaciones.Commands.ResponderConversacionWhatsApp;
using CaeManager.Application.Comunicaciones.Queries.ObtenerRecordatorioPropuestoConversacion;
using CaeManager.Application.Integraciones;
using CaeManager.Application.Tests.Clientes;
using CaeManager.Application.Tests.Common;
using CaeManager.Application.Tests.Integraciones;
using CaeManager.Domain.Common;
using CaeManager.Domain.Comunicaciones;
using CaeManager.Domain.Integraciones;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace CaeManager.Application.Tests.Comunicaciones;

/// <summary>
/// Ninguna persona envía un mensaje en una conversación decidiendo con los datos desfasados de su circuito Blazor: las
/// cuatro vías (correo, WhatsApp, migración a correo y recordatorio aprobado) autorizan y deciden con lo guardado en la base.
/// El doble del repositorio distingue lo rastreado de lo guardado (<see cref="ConversacionRepositorioFalso.DejarDesfasada"/>).
/// </summary>
public class PuertaEnvioConversacionTests
{
    private const string Telefono = "+34600111222";
    private const string TelefonoNuevo = "+34600999888";

    private readonly Guid _clientePropio = Guid.NewGuid();
    private readonly Guid _clienteAjeno = Guid.NewGuid();
    private readonly ConversacionRepositorioFalso _conversaciones = new();
    private readonly ConexionIntegracionRepositorioFalso _conexiones = new();
    private readonly IntegracionesQueryContextFalso _integraciones = new();
    private readonly LineaWhatsAppRepositorioFalso _lineas = new();
    private readonly WhatsAppCloudApiClientFalso _whatsApp = new();
    private readonly Microsoft365GraphClientFalso _graph = new();
    private readonly UnitOfWorkFalso _unitOfWork = new();
    private readonly RegistroExportacionFalso _registro = new();
    private readonly PropuestasFalsas _propuestas = new();

    /// <summary>El Gestor CAE solo tiene Asignación de Cartera sobre <see cref="_clientePropio"/>; una prueba puede cambiarla a mitad.</summary>
    private readonly List<Guid> _cartera;

    private MemoriasDeAutorizacion _memorias = MemoriasDePrueba.Crear();

    public PuertaEnvioConversacionTests() => _cartera = [_clientePropio];

    private AlcanceDatosServiceFalso Alcance() => new(tieneAccesoTotal: false, clienteIdsVisibles: _cartera);

    private ResponderConversacionCommandHandler Responder(bool remitenteSimulado = false) => new(
        _conversaciones, new ComunicacionesQueryContextFalso(), _conexiones, Alcance(), _graph, Acceso(), new FileStorageServiceFalso(), new FileStorageServiceFalso().ConApunte(),
        Options.Create(new ComunicacionesRemitenteOptions { PermitirRemitenteSimulado = remitenteSimulado }), _unitOfWork,
        NullLogger<ResponderConversacionCommandHandler>.Instance, _registro, new DescarteCambiosPendientesFalso(), _memorias,
        new ActorAuditoriaFijoFalso(), new TenantActualFijoFalso(), new CaeManager.Application.Tests.Clientes.TransaccionDeComandoFalsa());

    private ResponderConversacionWhatsAppCommandHandler ResponderWhatsApp() => new(
        _conversaciones, new ComunicacionesQueryContextFalso(), _conexiones, _lineas, Alcance(), _whatsApp, _unitOfWork,
        NullLogger<ResponderConversacionWhatsAppCommandHandler>.Instance, _registro, new DescarteCambiosPendientesFalso(), _memorias,
        new ActorAuditoriaFijoFalso(), new TenantActualFijoFalso(), new CaeManager.Application.Tests.Clientes.TransaccionDeComandoFalsa());

    private MigrarConversacionACorreoCommandHandler Migrar() => new(
        _conversaciones, new ComunicacionesQueryContextFalso(), _integraciones, _conexiones, Alcance(), _graph, Acceso(),
        new ResolucionParticipanteConversacionServiceFalso(), _unitOfWork, _registro, _memorias, new ActorAuditoriaFijoFalso(), new TenantActualFijoFalso(),
        new DescarteCambiosPendientesFalso(), new CaeManager.Application.Tests.Clientes.TransaccionDeComandoFalsa());

    private AprobarRecordatorioConversacionCommandHandler Aprobar() => new(
        _conversaciones, _conexiones, _propuestas, Alcance(), Responder(remitenteSimulado: true), _unitOfWork, new DescarteCambiosPendientesFalso(),
        _memorias, _trazas);

    private readonly TrazasDeAprobar _trazas = new();

    private sealed class TrazasDeAprobar : ILogger<AprobarRecordatorioConversacionCommandHandler>
    {
        public List<(string Texto, Exception? Excepcion)> Entradas { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Entradas.Add((formatter(state, exception), exception));
    }

    private AccesoGraphService Acceso()
    {
        var credenciales = new CredencialIntegracionRepositorioFalso();
        foreach (var conexion in _conexiones.Conexiones)
            credenciales.Agregar(new CredencialIntegracion(conexion.Id, "refresh-token"));
        return new AccesoGraphService(credenciales, _graph);
    }

    private ConexionIntegracion Buzon(Guid? clienteId = null)
    {
        var conexion = new ConexionIntegracion("cae@cliente.com", "Buzón CAE", clienteId).Verificada();
        _conexiones.Agregar(conexion);
        _integraciones.ConexionesLista.Add(conexion);
        return conexion;
    }

    private ConexionIntegracion Linea(Guid? clienteId = null)
    {
        var conexion = new ConexionIntegracion("+34686543364", "Línea", clienteId, ProveedorIntegracion.WhatsApp);
        _conexiones.Agregar(conexion);
        _lineas.Agregar(new LineaWhatsApp(
            conexion.Id, "111222333", "waba-1", "+34686543364", "token", ModoAsignacionLinea.GestorFijo, Guid.NewGuid()));
        return conexion;
    }

    private static Conversacion HiloCorreo(Guid clienteId, Guid conexionId, string mensajeExternoId = "msg-1", DateTime? fechaUtc = null)
    {
        var conversacion = new Conversacion("Vigencia documental", clienteId: clienteId);
        conversacion.AsociarConexion(conexionId, "hilo-1");
        conversacion.AgregarMensaje(DireccionMensaje.Entrante, CanalConversacion.Correo, "contacto@contraparte.es", "<p>Hola</p>",
            fechaUtc ?? DateTime.UtcNow.AddHours(-2), mensajeExternoId);
        return conversacion;
    }

    private static Conversacion HiloWhatsApp(Guid clienteId, Guid conexionId, int horasDesdeElEntrante, string telefono = Telefono)
    {
        var conversacion = Conversacion.CrearWhatsApp(telefono, conexionId, clienteId, Guid.NewGuid());
        conversacion.AgregarMensaje(DireccionMensaje.Entrante, CanalConversacion.WhatsApp, telefono, "Hola",
            DateTime.UtcNow.AddHours(-horasDesdeElEntrante), "wamid.in");
        return conversacion;
    }

    private void NadaHaSalido(Result resultado, string codigo)
    {
        resultado.EsFallido.Should().BeTrue("la decisión se toma con lo guardado, no con lo que el circuito tenía cargado");
        resultado.Error.Codigo.Should().Be(codigo);
        _graph.VecesEnviado.Should().Be(0);
        _whatsApp.EnviosRealizados.Should().BeEmpty();
        _unitOfWork.VecesGuardado.Should().Be(0);
    }

    [Fact]
    public async Task Correo_reasignado_a_otro_Cliente_empresarial_por_otra_persona_no_sale()
    {
        var buzon = Buzon();
        var rastreada = HiloCorreo(_clientePropio, buzon.Id);
        _conversaciones.DejarDesfasada(rastreada, HiloCorreo(_clienteAjeno, buzon.Id));

        var resultado = await Responder().Handle(new ResponderConversacionCommand(rastreada.Id, "<p>Hola</p>", rastreada.Version), CancellationToken.None);

        NadaHaSalido(resultado, "Conversacion.NoEncontrada");
    }

    [Fact]
    public async Task WhatsApp_reasignado_a_otro_Cliente_empresarial_por_otra_persona_no_sale()
    {
        var linea = Linea();
        var rastreada = HiloWhatsApp(_clientePropio, linea.Id, 1);
        _conversaciones.DejarDesfasada(rastreada, HiloWhatsApp(_clienteAjeno, linea.Id, 1));

        var resultado = await ResponderWhatsApp().Handle(
            new ResponderConversacionWhatsAppCommand(rastreada.Id, "Hola", rastreada.Version), CancellationToken.None);

        NadaHaSalido(resultado, "Conversacion.NoEncontrada");
    }

    [Fact]
    public async Task Migracion_a_correo_reasignada_a_otro_Cliente_empresarial_por_otra_persona_no_sale()
    {
        Buzon();
        var linea = Linea();
        var rastreada = HiloWhatsApp(_clientePropio, linea.Id, 30);
        _conversaciones.DejarDesfasada(rastreada, HiloWhatsApp(_clienteAjeno, linea.Id, 30));

        var resultado = await Migrar().Handle(
            new MigrarConversacionACorreoCommand(rastreada.Id, "contacto@contraparte.es", "<p>Hola</p>"), CancellationToken.None);

        NadaHaSalido(resultado, "Conversacion.NoEncontrada");
    }

    [Fact]
    public async Task Recordatorio_de_un_hilo_reasignado_por_otra_persona_ni_se_aprueba_ni_se_descarta_ni_sale()
    {
        var (rastreada, propuesta) = EsperaConPropuesta();
        _conversaciones.DejarDesfasada(rastreada, new Conversacion("Documentación pendiente", clienteId: _clienteAjeno));

        var resultado = await Aprobar().Handle(
            new AprobarRecordatorioConversacionCommand(rastreada.Id, propuesta.Id, "Hola", rastreada.Version), CancellationToken.None);

        NadaHaSalido(resultado, "Conversacion.NoEncontrada");
        propuesta.Estado.Should().Be(EstadoPropuestaRecordatorio.Pendiente, "la puerta va antes de Aprobar y de Descartar, que guardan");
        rastreada.Mensajes.Should().BeEmpty();
    }

    [Fact]
    public async Task WhatsApp_decide_la_ventana_con_el_ultimo_entrante_guardado()
    {
        var linea = Linea();
        var rastreada = HiloWhatsApp(_clientePropio, linea.Id, 30);
        var vista = HiloWhatsApp(_clientePropio, linea.Id, 1);
        _conversaciones.DejarDesfasada(rastreada, vista);

        var resultado = await ResponderWhatsApp().Handle(
            new ResponderConversacionWhatsAppCommand(rastreada.Id, "Hola", vista.Version), CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue("un entrante que el circuito no había visto reabrió la ventana de 24 horas");
        _whatsApp.EnviosRealizados.Should().ContainSingle();
    }

    [Fact]
    public async Task WhatsApp_sale_al_telefono_guardado_y_no_al_que_el_circuito_tenia()
    {
        var linea = Linea();
        var rastreada = HiloWhatsApp(_clientePropio, linea.Id, 1);
        var vista = HiloWhatsApp(_clientePropio, linea.Id, 1, TelefonoNuevo);
        _conversaciones.DejarDesfasada(rastreada, vista);

        await ResponderWhatsApp().Handle(new ResponderConversacionWhatsAppCommand(rastreada.Id, "Hola", vista.Version), CancellationToken.None);

        _whatsApp.EnviosRealizados.Should().ContainSingle().Which.Telefono.Should().Be(TelefonoNuevo);
    }

    [Fact]
    public async Task Migracion_a_correo_no_sale_si_un_entrante_guardado_reabrio_la_ventana()
    {
        Buzon();
        var linea = Linea();
        var rastreada = HiloWhatsApp(_clientePropio, linea.Id, 30);
        _conversaciones.DejarDesfasada(rastreada, HiloWhatsApp(_clientePropio, linea.Id, 1));

        var resultado = await Migrar().Handle(
            new MigrarConversacionACorreoCommand(rastreada.Id, "contacto@contraparte.es", "<p>Hola</p>"), CancellationToken.None);

        NadaHaSalido(resultado, "Conversacion.VentanaAbierta");
    }

    [Fact]
    public async Task Correo_responde_al_ultimo_entrante_guardado_y_registra_el_mensaje_en_la_conversacion_guardada()
    {
        var buzon = Buzon();
        var rastreada = HiloCorreo(_clientePropio, buzon.Id, "msg-antiguo");
        var guardada = HiloCorreo(_clientePropio, buzon.Id, "msg-nuevo", DateTime.UtcNow.AddMinutes(-5));
        _conversaciones.DejarDesfasada(rastreada, guardada);

        var resultado = await Responder().Handle(new ResponderConversacionCommand(rastreada.Id, "<p>Hola</p>", guardada.Version), CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue();
        _graph.UltimoMensajeExternoIdRespondido.Should().Be("msg-nuevo", "el destinatario de un /reply es quien escribió ese mensaje");
        guardada.Mensajes.Should().ContainSingle(m => m.Direccion == DireccionMensaje.Saliente);
        rastreada.Mensajes.Should().NotContain(m => m.Direccion == DireccionMensaje.Saliente,
            "guardar sobre la versión desfasada chocaría con el token de concurrencia después de haber enviado");
    }

    /// <summary>Ha entrado un correo que la pantalla no enseñaba: la respuesta saldría hacia quien lo escribió.</summary>
    [Fact]
    public async Task Correo_no_sale_si_se_escribio_sobre_una_version_anterior_de_la_conversacion()
    {
        var buzon = Buzon();
        var vista = HiloCorreo(_clientePropio, buzon.Id, "msg-antiguo");
        var guardada = HiloCorreo(_clientePropio, buzon.Id, "msg-nuevo", DateTime.UtcNow.AddMinutes(-5));
        _conversaciones.DejarDesfasada(vista, guardada);

        var resultado = await Responder().Handle(new ResponderConversacionCommand(vista.Id, "<p>Hola</p>", vista.Version), CancellationToken.None);

        NadaHaSalido(resultado, "Conversacion.CambioAntesDeEnviar");
        guardada.Mensajes.Should().NotContain(m => m.Direccion == DireccionMensaje.Saliente);
    }

    [Fact]
    public void Una_respuesta_sin_version_vista_no_es_valida() =>
        new ResponderConversacionCommandValidator().Validate(new ResponderConversacionCommand(Guid.NewGuid(), "<p>Hola</p>", Guid.Empty))
            .Errors.Should().ContainSingle().Which.PropertyName.Should().Be(nameof(ResponderConversacionCommand.VersionVista));

    /// <summary>En la lectura <paramref name="lectura"/> del ancla, otra persona ya ha guardado <paramref name="guardada"/>.</summary>
    private void OtraPersonaGuardaEnLaLectura(int lectura, Conversacion abierta, Conversacion guardada) =>
        _conversaciones.AlLeerAncla = n =>
        {
            if (n == lectura) _conversaciones.DejarDesfasada(abierta, guardada);
        };

    [Theory]
    [InlineData(true, "Conversacion.NoEncontrada")]
    [InlineData(false, "Conversacion.CambioAntesDeEnviar")]
    public async Task Correo_no_sale_si_la_conversacion_cambia_entre_abrir_la_puerta_y_llamar_a_Graph(bool reasignada, string codigo)
    {
        var buzon = Buzon();
        var abierta = HiloCorreo(_clientePropio, buzon.Id);
        _conversaciones.Agregar(abierta);
        OtraPersonaGuardaEnLaLectura(2, abierta, HiloCorreo(reasignada ? _clienteAjeno : _clientePropio, buzon.Id));

        var resultado = await Responder().Handle(new ResponderConversacionCommand(abierta.Id, "<p>Hola</p>", abierta.Version), CancellationToken.None);

        NadaHaSalido(resultado, codigo);
        abierta.Mensajes.Should().NotContain(m => m.Direccion == DireccionMensaje.Saliente);
    }

    [Theory]
    [InlineData(true, "Conversacion.NoEncontrada")]
    [InlineData(false, "Conversacion.CambioAntesDeEnviar")]
    public async Task WhatsApp_no_sale_si_la_conversacion_cambia_entre_abrir_la_puerta_y_llamar_a_Meta(bool reasignada, string codigo)
    {
        var linea = Linea();
        var abierta = HiloWhatsApp(_clientePropio, linea.Id, 1);
        _conversaciones.Agregar(abierta);
        OtraPersonaGuardaEnLaLectura(2, abierta, HiloWhatsApp(reasignada ? _clienteAjeno : _clientePropio, linea.Id, 1));

        var resultado = await ResponderWhatsApp().Handle(
            new ResponderConversacionWhatsAppCommand(abierta.Id, "Hola", abierta.Version), CancellationToken.None);

        NadaHaSalido(resultado, codigo);
    }

    [Theory]
    [InlineData(2, 0)]
    [InlineData(3, 1)]
    public async Task Migracion_a_correo_no_sale_si_la_conversacion_cambia_antes_o_despues_de_crear_el_borrador(int lectura, int borradores)
    {
        Buzon();
        var linea = Linea();
        var abierta = HiloWhatsApp(_clientePropio, linea.Id, 30);
        _conversaciones.Agregar(abierta);
        OtraPersonaGuardaEnLaLectura(lectura, abierta, HiloWhatsApp(_clienteAjeno, linea.Id, 30));

        var resultado = await Migrar().Handle(
            new MigrarConversacionACorreoCommand(abierta.Id, "contacto@contraparte.es", "<p>Hola</p>"), CancellationToken.None);

        NadaHaSalido(resultado, "Conversacion.NoEncontrada");
        _graph.BorradoresNoEnviados.Should().Be(borradores, "con el borrador ya creado, la puerta se repite antes de enviarlo");
    }

    [Fact]
    public async Task La_ultima_comprobacion_recalcula_el_alcance_y_no_repite_el_memoizado()
    {
        var linea = Linea();
        var abierta = HiloWhatsApp(_clientePropio, linea.Id, 1);
        _conversaciones.Agregar(abierta);
        var invalidador = new InvalidadorQueCuenta();
        var memo = new MemoQueCuenta();
        _memorias = MemoriasDePrueba.Crear(invalidador, [memo]);
        var invalidadoAlLeer = new List<(int Alcance, int Memo)>();
        _conversaciones.AlLeerAncla = _ => invalidadoAlLeer.Add((invalidador.Veces, memo.Veces));

        (await ResponderWhatsApp().Handle(new ResponderConversacionWhatsAppCommand(abierta.Id, "Hola", abierta.Version), CancellationToken.None))
            .EsExitoso.Should().BeTrue();

        invalidadoAlLeer.Should().Equal([(0, 0), (1, 1), (1, 1)],
            "al abrir ya los descartó el pipeline; antes de enviar los descarta la puerta, también el del Producto Contratado; "
            + "la tercera lectura es del registro del mensaje ya enviado, que no vuelve a autorizar");
    }

    /// <summary>
    /// El marco que acota Comunicaciones lo fija el pipeline una vez por comando. Si el Tenant propietario deja de tener
    /// Outbound mientras se envía, la última comprobación ya se hace acotada: un hilo anclado a un Cliente empresarial no sale.
    /// </summary>
    [Fact]
    public async Task Si_el_Tenant_pasa_a_ser_solo_Inbound_durante_el_envio_no_sale()
    {
        var linea = Linea();
        var abierta = HiloWhatsApp(_clientePropio, linea.Id, 1);
        _conversaciones.Agregar(abierta);
        _memorias = MemoriasDePrueba.Crear(cierraPorSoloInbound: () => true);

        var resultado = await ResponderWhatsApp().Handle(
            new ResponderConversacionWhatsAppCommand(abierta.Id, "Hola", abierta.Version), CancellationToken.None);

        NadaHaSalido(resultado, "Conversacion.NoEncontrada");
        AmbitoComunicacionesSoloInbound.Activo.Should().BeFalse("el marco recalculado solo dura lo que la comprobación");
    }

    /// <summary>
    /// Con el <see cref="CriterioDeOutbound"/> real, que memoriza el Producto Contratado: la respuesta «tiene Outbound» ya está
    /// memorizada al empezar, como la deja la guarda del pipeline, y el Tenant propietario pasa a ser solo Inbound con el envío
    /// en marcha. Si la puerta no descarta esa memoria, el mensaje sale.
    /// </summary>
    [Fact]
    public async Task Si_el_Producto_Contratado_cambia_con_el_criterio_real_ya_memorizado_no_sale()
    {
        var (abierta, _, enviar) = Preparar(ViaDePrueba.WhatsApp, null);
        var producto = new ProductoContratadoMutable();
        var (criterio, _) = ConCriterioReal(producto, PapelActivo.TenantDeOrigen);
        (await criterio.CierraPorSoloInboundAsync(PapelActivo.TenantDeOrigen)).Should().BeFalse();
        var memorizado = new List<bool>();
        _conversaciones.AlLeerAncla = n =>
        {
            if (n != 1) return;
            producto.SoloInbound = true;
            memorizado.Add(criterio.CierraPorSoloInboundAsync(PapelActivo.TenantDeOrigen).GetAwaiter().GetResult());
        };

        var resultado = await enviar();

        memorizado.Should().Equal([false], "control del instrumento: contratado el cambio, el criterio sigue respondiendo lo memorizado");
        NadaHaSalido(resultado, "Conversacion.NoEncontrada");
        abierta.Mensajes.Should().ContainSingle("solo el entrante");
    }

    /// <summary>
    /// El papel activo no se memoriza, y la puerta tampoco se queda con el del principio: quien empieza con uno que el Producto
    /// Contratado no acota y termina con el de Tenant de origen de un Tenant solo Inbound no envía a un Cliente empresarial.
    /// </summary>
    [Theory]
    [InlineData(PapelActivo.TenantDeOrigen, false)]
    [InlineData(PapelActivo.Outbound, true)]
    public async Task El_papel_activo_que_decide_es_el_de_justo_antes_de_enviar(PapelActivo papelAlEnviar, bool sale)
    {
        var (_, _, enviar) = Preparar(ViaDePrueba.WhatsApp, null);
        var (_, usuario) = ConCriterioReal(new ProductoContratadoMutable { SoloInbound = true }, PapelActivo.Outbound);
        _conversaciones.AlLeerAncla = n => { if (n == 1) usuario.Papel = papelAlEnviar; };

        var resultado = await enviar();

        if (sale)
            resultado.EsExitoso.Should().BeTrue("control: con el papel Outbound el Producto Contratado del Tenant no acota");
        else
            NadaHaSalido(resultado, "Conversacion.NoEncontrada");
    }

    /// <summary>Las memorias como en producción: el criterio real es a la vez el que decide y una de las memorias que se descartan.</summary>
    private (CriterioDeOutbound Criterio, UsuarioConPapel Usuario) ConCriterioReal(ITenantSoloInbound producto, PapelActivo papel)
    {
        var criterio = new CriterioDeOutbound(new ServiceCollection()
            .AddSingleton<ITenantActual>(new TenantFijo(Guid.NewGuid()))
            .AddSingleton(producto)
            .BuildServiceProvider());
        var usuario = new UsuarioConPapel { Papel = papel };
        _memorias = new MemoriasDeAutorizacion(new InvalidadorAlcanceInerte(), [criterio], usuario, criterio);
        return (criterio, usuario);
    }

    private sealed class ProductoContratadoMutable : ITenantSoloInbound
    {
        public bool SoloInbound { get; set; }

        public Task<bool> EsSoloInboundAsync(Guid tenantId, CancellationToken cancellationToken = default) => Task.FromResult(SoloInbound);
    }

    private sealed class UsuarioConPapel : CurrentUserServiceFalso, ICurrentUserService
    {
        public PapelActivo Papel { get; set; }

        public Task<PapelActivo> ObtenerPapelActivoAsync() => Task.FromResult(Papel);
    }

    private sealed class TenantFijo(Guid tenantId) : ITenantActual
    {
        public Guid? TenantId => tenantId;
    }

    [Fact]
    public async Task El_marco_solo_Inbound_ya_fijado_nunca_se_abre_al_recalcularlo()
    {
        var memorias = MemoriasDePrueba.Crear(cierraPorSoloInbound: () => false);
        (await memorias.VolverAAcotarComunicacionesAsync(CancellationToken.None)).Should().BeFalse();

        using var _ = AmbitoComunicacionesSoloInbound.Fijar(true);
        (await memorias.VolverAAcotarComunicacionesAsync(CancellationToken.None)).Should().BeTrue();
    }

    /// <summary>
    /// La conversación pasó al Cliente empresarial de quien envía, pero su buzón sigue siendo el dedicado a otro: ver la
    /// conversación no basta para escribir desde ese buzón.
    /// </summary>
    [Theory]
    [InlineData(ViaDePrueba.Correo, "Conversacion.BuzonFueraDeCartera")]
    [InlineData(ViaDePrueba.WhatsApp, "ConversacionWhatsApp.LineaFueraDeCartera")]
    [InlineData(ViaDePrueba.Recordatorio, "Conversacion.BuzonFueraDeCartera")]
    public async Task No_sale_por_el_buzon_o_la_linea_de_otro_Cliente_empresarial(ViaDePrueba via, string codigo)
    {
        var (abierta, propuesta, enviar) = Preparar(via, _clienteAjeno);

        var resultado = await enviar();

        NadaHaSalido(resultado, codigo);
        _registro.Filas.Should().BeEmpty("la puerta lo rechaza al abrir, antes de registrar ninguna salida");
        abierta.Mensajes.Should().ContainSingle("solo el entrante");
        (propuesta?.Estado ?? EstadoPropuestaRecordatorio.Pendiente).Should().Be(EstadoPropuestaRecordatorio.Pendiente);
    }

    [Theory]
    [InlineData(ViaDePrueba.Correo)]
    [InlineData(ViaDePrueba.WhatsApp)]
    [InlineData(ViaDePrueba.Recordatorio)]
    public async Task Sale_por_el_buzon_o_la_linea_del_Cliente_empresarial_propio(ViaDePrueba via)
    {
        var (_, _, enviar) = Preparar(via, _clientePropio);

        (await enviar()).EsExitoso.Should().BeTrue();
        (_graph.VecesEnviado + _whatsApp.EnviosRealizados.Count).Should().Be(1);
    }

    /// <summary>Otra persona dedica el buzón a otro Cliente empresarial con la puerta ya abierta.</summary>
    [Theory]
    [InlineData(ViaDePrueba.Correo, 2, "Conversacion.BuzonFueraDeCartera")]
    [InlineData(ViaDePrueba.WhatsApp, 2, "ConversacionWhatsApp.LineaFueraDeCartera")]
    [InlineData(ViaDePrueba.Recordatorio, 3, "Conversacion.BuzonFueraDeCartera")]
    public async Task No_sale_si_el_buzon_o_la_linea_pasa_a_otro_Cliente_empresarial_antes_de_enviar(
        ViaDePrueba via, int lectura, string codigo)
    {
        var (abierta, propuesta, enviar) = Preparar(via, _clientePropio);
        _conexiones.AlLeerAncla = n =>
        {
            if (n == lectura) _conexiones.CambiarDuenoEnBase(abierta.ConexionIntegracionId!.Value, _clienteAjeno);
        };

        var resultado = await enviar();

        resultado.Error.Codigo.Should().Be(codigo);
        _graph.VecesEnviado.Should().Be(0);
        _whatsApp.EnviosRealizados.Should().BeEmpty();
        abierta.Mensajes.Should().ContainSingle("solo el entrante");
        (propuesta?.Estado ?? EstadoPropuestaRecordatorio.Pendiente).Should().Be(EstadoPropuestaRecordatorio.Pendiente,
            "un recordatorio que no salió se puede volver a aprobar");
    }

    /// <summary>
    /// El buzón que se eligió para migrar deja de corresponder a la conversación, antes o después de crear el borrador. Quien
    /// envía tiene cartera sobre los dos Clientes empresariales: lo que falla no es su alcance, es de quién es el buzón.
    /// </summary>
    [Theory]
    [InlineData(1, 0, false)]
    [InlineData(2, 1, false)]
    [InlineData(1, 0, true)]
    [InlineData(2, 1, true)]
    public async Task Migracion_a_correo_no_sale_si_el_buzon_elegido_pasa_a_otro_Cliente_empresarial_o_a_ser_personal(
        int lectura, int borradores, bool personal)
    {
        var buzon = Buzon();
        _cartera.Add(_clienteAjeno);
        var abierta = HiloWhatsApp(_clientePropio, Linea().Id, 30);
        _conversaciones.Agregar(abierta);
        _conexiones.AlLeerAncla = n =>
        {
            if (n == lectura) _conexiones.CambiarDuenoEnBase(buzon.Id, personal ? null : _clienteAjeno, personal ? Guid.NewGuid() : null);
        };

        var resultado = await Migrar().Handle(
            new MigrarConversacionACorreoCommand(abierta.Id, "contacto@contraparte.es", "<p>Hola</p>"), CancellationToken.None);

        NadaHaSalido(resultado, "Conversacion.BuzonCambioAntesDeEnviar");
        _graph.BorradoresNoEnviados.Should().Be(borradores);
    }

    [Theory]
    [InlineData(ViaDePrueba.Correo)]
    [InlineData(ViaDePrueba.WhatsApp)]
    [InlineData(ViaDePrueba.Migracion)]
    [InlineData(ViaDePrueba.Recordatorio)]
    public async Task Desde_una_conversacion_que_se_vinculo_a_otra_no_sale_nada(ViaDePrueba via)
    {
        var (abierta, propuesta, enviar) = Preparar(via, null);
        _conversaciones.Absorbidas.Add(abierta.Id);

        var resultado = await enviar();

        NadaHaSalido(resultado, "Conversacion.VinculadaAOtra");
        _registro.Filas.Should().BeEmpty("la puerta lo rechaza al abrir");
        (propuesta?.Estado ?? EstadoPropuestaRecordatorio.Pendiente).Should().Be(EstadoPropuestaRecordatorio.Pendiente);
    }

    [Fact]
    public async Task Si_la_conversacion_se_vincula_a_otra_antes_de_enviar_no_sale_y_dice_por_que()
    {
        var (abierta, _, enviar) = Preparar(ViaDePrueba.WhatsApp, null);
        _conversaciones.AlLeerAncla = n => { if (n == 2) _conversaciones.Absorbidas.Add(abierta.Id); };

        NadaHaSalido(await enviar(), "Conversacion.VinculadaAOtra");
    }

    [Fact]
    public async Task En_una_conversacion_Cerrada_que_no_se_vinculo_a_otra_se_puede_responder()
    {
        var (abierta, _, enviar) = Preparar(ViaDePrueba.Correo, null);
        abierta.CambiarEstado(EstadoConversacion.Cerrada, DateTime.UtcNow).EsExitoso.Should().BeTrue();

        (await enviar()).EsExitoso.Should().BeTrue();
        _graph.VecesEnviado.Should().Be(1);
    }

    /// <summary>
    /// Con cambios del circuito sin guardar y la misma versión que la base, el guardado que registra el envío (o el que
    /// aprueba el recordatorio) los volcaría sin que nadie lo hubiera decidido.
    /// </summary>
    [Theory]
    [InlineData(ViaDePrueba.Correo)]
    [InlineData(ViaDePrueba.WhatsApp)]
    [InlineData(ViaDePrueba.Migracion)]
    [InlineData(ViaDePrueba.Recordatorio)]
    public async Task Con_cambios_propios_sin_guardar_y_la_misma_version_ni_sale_ni_se_guarda(ViaDePrueba via)
    {
        var (abierta, propuesta, enviar) = Preparar(via, null);
        _conversaciones.ConCambiosPendientes.Add(abierta.Id);

        var resultado = await enviar();

        NadaHaSalido(resultado, "Conversacion.CambiosSinGuardar");
        _registro.Filas.Should().BeEmpty("la puerta lo rechaza al abrir");
        (propuesta?.Estado ?? EstadoPropuestaRecordatorio.Pendiente).Should().Be(EstadoPropuestaRecordatorio.Pendiente);
    }

    [Fact]
    public async Task Con_cambios_que_aparecen_despues_de_abrir_la_puerta_tampoco_sale()
    {
        var (abierta, _, enviar) = Preparar(ViaDePrueba.WhatsApp, null);
        _conversaciones.AlLeerAncla = n => { if (n == 2) _conversaciones.ConCambiosPendientes.Add(abierta.Id); };

        NadaHaSalido(await enviar(), "Conversacion.CambiosSinGuardar");
    }

    /// <summary>Al vincular un hilo de WhatsApp a uno de correo, sus mensajes quedan aquí con el identificador de WhatsApp.</summary>
    [Fact]
    public async Task Correo_responde_al_ultimo_entrante_de_correo_aunque_haya_uno_de_WhatsApp_mas_reciente()
    {
        var (abierta, _, enviar) = Preparar(ViaDePrueba.Correo, null);
        abierta.AgregarMensaje(DireccionMensaje.Entrante, CanalConversacion.WhatsApp, Telefono, "Hola",
            DateTime.UtcNow.AddMinutes(-5), "wamid.movido");

        (await enviar()).EsExitoso.Should().BeTrue();

        _graph.UltimoMensajeExternoIdRespondido.Should().Be("msg-1", "a Graph solo se le entrega un identificador de Graph");
        abierta.Mensajes.AsQueryable().AQuienResponderia().Should().ContainSingle(
            "el «Para» que se anuncia en el recordatorio sale del mismo filtro").Which.MensajeExternoId.Should().Be("msg-1");
    }

    [Fact]
    public async Task Correo_sin_ningun_entrante_de_correo_no_tiene_a_quien_responder()
    {
        var buzon = Buzon();
        var conversacion = new Conversacion("Vigencia documental", clienteId: _clientePropio);
        conversacion.AsociarConexion(buzon.Id, "hilo-1");
        conversacion.AgregarMensaje(DireccionMensaje.Entrante, CanalConversacion.WhatsApp, Telefono, "Hola",
            DateTime.UtcNow.AddMinutes(-5), "wamid.movido");
        _conversaciones.Agregar(conversacion);

        var resultado = await Responder().Handle(new ResponderConversacionCommand(conversacion.Id, "<p>Hola</p>", conversacion.Version), CancellationToken.None);

        NadaHaSalido(resultado, "Conversacion.SinMensajeOrigen");
    }

    [Fact]
    public async Task Solo_se_marca_aprobada_al_llegar_a_la_puerta_de_entrega_de_Graph()
    {
        var (_, propuesta, enviar) = Preparar(ViaDePrueba.Recordatorio, null);
        var guardados = EstadosEnCadaGuardado(propuesta!);

        (await enviar()).EsExitoso.Should().BeTrue();

        guardados.Should().StartWith([EstadoPropuestaRecordatorio.Reservada, EstadoPropuestaRecordatorio.Aprobada]);
        _graph.VecesEnviado.Should().Be(1);
    }

    /// <summary>La otra parte contesta con el recordatorio ya reservado y a punto de salir (tercera lectura: aprobar, responder, enviar).</summary>
    [Fact]
    public async Task Recordatorio_no_sale_si_la_otra_parte_contesta_antes_de_enviarlo_y_queda_descartado()
    {
        var (abierta, propuesta, enviar) = Preparar(ViaDePrueba.Recordatorio, null);
        OtraPersonaGuardaEnLaLectura(3, abierta, HiloCorreo(_clientePropio, abierta.ConexionIntegracionId!.Value));
        var guardados = EstadosEnCadaGuardado(propuesta!);

        var resultado = await enviar();

        resultado.Error.Codigo.Should().Be("Recordatorio.YaNoAplica");
        _graph.VecesEnviado.Should().Be(0);
        guardados.Should().Equal([EstadoPropuestaRecordatorio.Reservada, EstadoPropuestaRecordatorio.Descartada],
            "se reservó antes de enviar y la espera terminó: sin el último guardado, la base la dejaría Reservada sin haber salido");
    }

    /// <summary>
    /// Un correo atrasado de otro interlocutor, posterior al último entrante pero anterior al inicio de la espera, no la termina:
    /// la propuesta sigue vigente y el destinatario es otro.
    /// </summary>
    [Fact]
    public async Task Recordatorio_solo_sale_al_destinatario_que_se_veia_al_aprobarlo()
    {
        var (abierta, propuesta, _) = Preparar(ViaDePrueba.Recordatorio, null);
        var vista = await VerPropuestaAsync(abierta, propuesta!);
        vista.Destinatario.Should().Be("contacto@contraparte.es");
        LlegaAtrasadoElCorreoDeOtroInterlocutor(abierta);

        var conLaAnterior = await AprobarConAsync(abierta, vista);

        NadaHaSalido(conLaAnterior, "Conversacion.CambioAntesDeEnviar");
        abierta.Mensajes.Should().NotContain(m => m.Direccion == DireccionMensaje.Saliente);
        propuesta!.Estado.Should().Be(EstadoPropuestaRecordatorio.Pendiente, "se puede revisar y aprobar otra vez");

        var releida = await VerPropuestaAsync(abierta, propuesta);
        releida.Destinatario.Should().Be("otro@contraparte.es");

        (await AprobarConAsync(abierta, releida)).EsExitoso.Should().BeTrue();

        _graph.VecesEnviado.Should().Be(1);
        _graph.UltimoMensajeExternoIdRespondido.Should().Be("msg-b", "es el mensaje del destinatario que se mostraba");
    }

    /// <summary>La respuesta vuelve a leer la conversación: sin comparar esa copia, el correo que entra ahí decidiría a quién sale.</summary>
    [Fact]
    public async Task Recordatorio_no_sale_si_el_correo_de_otro_interlocutor_entra_entre_reservarlo_y_releer_la_conversacion()
    {
        var (abierta, propuesta, enviar) = Preparar(ViaDePrueba.Recordatorio, null);
        _conversaciones.AlLeerAncla = n =>
        {
            if (n == 2) LlegaAtrasadoElCorreoDeOtroInterlocutor(abierta);
        };
        var guardados = EstadosEnCadaGuardado(propuesta!);

        var resultado = await enviar();

        resultado.Error.Codigo.Should().Be("Conversacion.CambioAntesDeEnviar");
        _graph.VecesEnviado.Should().Be(0);
        abierta.Mensajes.Should().NotContain(m => m.Direccion == DireccionMensaje.Saliente);
        guardados.Should().Equal([EstadoPropuestaRecordatorio.Reservada, EstadoPropuestaRecordatorio.Pendiente],
            "la espera sigue: la propuesta se libera para aprobarla con el destinatario nuevo a la vista");
    }

    /// <summary>
    /// Otra persona guarda entre la lectura del ancla y la carga de la conversación. <paramref name="carga"/>: 1, al abrir el
    /// recordatorio; 2, al abrir la respuesta, con la propuesta ya reservada.
    /// </summary>
    private void OtraPersonaGuardaAntesDeCargar(int carga, Action guardar)
    {
        var cargas = 0;
        _conversaciones.AlReleer = _ =>
        {
            if (++cargas == carga) guardar();
        };
    }

    [Theory]
    [InlineData(1, new EstadoPropuestaRecordatorio[0])]
    [InlineData(2, new[] { EstadoPropuestaRecordatorio.Reservada, EstadoPropuestaRecordatorio.Pendiente })]
    public async Task Recordatorio_ya_no_aplica_y_no_se_escribe_si_la_espera_termina_entre_leer_el_ancla_y_cargar_la_conversacion(
        int carga, EstadoPropuestaRecordatorio[] esperados)
    {
        var (abierta, propuesta, enviar) = Preparar(ViaDePrueba.Recordatorio, null);
        OtraPersonaGuardaAntesDeCargar(carga, () =>
            _conversaciones.DejarDesfasada(abierta, HiloCorreo(_clientePropio, abierta.ConexionIntegracionId!.Value)));
        var guardados = EstadosEnCadaGuardado(propuesta!);

        var resultado = await enviar();

        resultado.Error.Codigo.Should().Be("Recordatorio.YaNoAplica", "el motivo es que contestaron, no que la conversación haya cambiado");
        _graph.VecesEnviado.Should().Be(0);
        guardados.Should().Equal(esperados, "solo se suelta la reserva: la descarta el proceso de fondo");
    }

    [Fact]
    public async Task Recordatorio_que_ya_estaba_descartado_dice_que_ya_no_aplica_si_la_espera_termino()
    {
        var (abierta, propuesta, enviar) = Preparar(ViaDePrueba.Recordatorio, null);
        propuesta!.Descartar(DateTime.UtcNow).EsExitoso.Should().BeTrue();
        _conversaciones.DejarDesfasada(abierta, HiloCorreo(_clientePropio, abierta.ConexionIntegracionId!.Value));

        var resultado = await enviar();

        NadaHaSalido(resultado, "Recordatorio.YaNoAplica");
        _unitOfWork.TokensDeGuardado.Should().BeEmpty();
    }

    /// <summary>Lo que entra termina la espera y además saca la conversación de la cartera: no se dice nada de ella ni se descarta.</summary>
    [Theory]
    [InlineData(1, new EstadoPropuestaRecordatorio[0])]
    [InlineData(2, new[] { EstadoPropuestaRecordatorio.Reservada, EstadoPropuestaRecordatorio.Pendiente })]
    public async Task Recordatorio_de_una_conversacion_que_deja_de_verse_no_dice_que_la_espera_termino(
        int carga, EstadoPropuestaRecordatorio[] esperados)
    {
        var (abierta, propuesta, enviar) = Preparar(ViaDePrueba.Recordatorio, null);
        OtraPersonaGuardaAntesDeCargar(carga, () =>
            _conversaciones.DejarDesfasada(abierta, HiloCorreo(_clienteAjeno, abierta.ConexionIntegracionId!.Value)));
        var guardados = EstadosEnCadaGuardado(propuesta!);

        var resultado = await enviar();

        resultado.Error.Codigo.Should().Be("Conversacion.NoEncontrada");
        _graph.VecesEnviado.Should().Be(0);
        guardados.Should().Equal(esperados);
        propuesta!.Estado.Should().Be(EstadoPropuestaRecordatorio.Pendiente);
    }

    [Theory]
    [InlineData(1, new EstadoPropuestaRecordatorio[0])]
    [InlineData(2, new[] { EstadoPropuestaRecordatorio.Reservada, EstadoPropuestaRecordatorio.Pendiente })]
    public async Task Recordatorio_sigue_pendiente_si_lo_que_entra_antes_de_cargar_no_termina_la_espera(
        int carga, EstadoPropuestaRecordatorio[] esperados)
    {
        var (abierta, propuesta, enviar) = Preparar(ViaDePrueba.Recordatorio, null);
        OtraPersonaGuardaAntesDeCargar(carga, () => LlegaAtrasadoElCorreoDeOtroInterlocutor(abierta));
        var guardados = EstadosEnCadaGuardado(propuesta!);

        var resultado = await enviar();

        resultado.Error.Codigo.Should().Be("Conversacion.CambioAntesDeEnviar");
        _graph.VecesEnviado.Should().Be(0);
        guardados.Should().Equal(esperados);
    }

    public enum CambioDeAcceso { Vinculada, BuzonAjeno, CarteraRevocada, SoloInbound }

    /// <summary>
    /// Con la espera ya terminada, además se pierde el acceso o la salida. En los dos últimos casos lo guardado de la
    /// conversación sigue siendo visible con lo que el Command tenía memoizado al empezar: solo se nota si se recalcula.
    /// </summary>
    [Theory]
    [InlineData(CambioDeAcceso.Vinculada, "Conversacion.VinculadaAOtra")]
    [InlineData(CambioDeAcceso.BuzonAjeno, "Conversacion.BuzonFueraDeCartera")]
    [InlineData(CambioDeAcceso.CarteraRevocada, "Conversacion.NoEncontrada")]
    [InlineData(CambioDeAcceso.SoloInbound, "Conversacion.NoEncontrada")]
    public async Task Recordatorio_sin_acceso_al_volver_a_leer_no_dice_que_la_espera_termino(
        CambioDeAcceso cambio, string codigo)
    {
        var (abierta, propuesta, enviar) = Preparar(ViaDePrueba.Recordatorio, null);
        var buzonAjeno = Buzon(_clienteAjeno).Id;
        var producto = new ProductoContratadoMutable();
        var revocada = false;
        if (cambio == CambioDeAcceso.SoloInbound)
        {
            var (criterio, _) = ConCriterioReal(producto, PapelActivo.TenantDeOrigen);
            (await criterio.CierraPorSoloInboundAsync(PapelActivo.TenantDeOrigen)).Should().BeFalse("control: queda memorizado");
        }
        else
        {
            _memorias = MemoriasDePrueba.Crear(new InvalidadorQueAplica(() => { if (revocada) _cartera.Clear(); }));
        }

        OtraPersonaGuardaAntesDeCargar(1, () =>
        {
            _conversaciones.DejarDesfasada(abierta, HiloCorreo(
                _clientePropio, cambio == CambioDeAcceso.BuzonAjeno ? buzonAjeno : abierta.ConexionIntegracionId!.Value));
            if (cambio == CambioDeAcceso.Vinculada) _conversaciones.Absorbidas.Add(abierta.Id);
            revocada = cambio == CambioDeAcceso.CarteraRevocada;
            producto.SoloInbound = cambio == CambioDeAcceso.SoloInbound;
        });

        var resultado = await enviar();

        NadaHaSalido(resultado, codigo);
        propuesta!.Estado.Should().Be(EstadoPropuestaRecordatorio.Pendiente);
        _unitOfWork.TokensDeGuardado.Should().BeEmpty();
        AmbitoComunicacionesSoloInbound.Activo.Should().BeFalse("el marco recalculado solo dura lo que la comprobación");
    }

    /// <summary>La cartera memoizada: la revocación solo se nota cuando se descarta la memoria.</summary>
    private sealed class InvalidadorQueAplica(Action alInvalidar) : IInvalidadorAlcance
    {
        public void Invalidar() => alInvalidar();
    }

    [Fact]
    public async Task Si_falla_averiguar_por_que_choco_la_aprobacion_sigue_el_conflicto_original_y_el_segundo_se_traza_sin_datos()
    {
        var (abierta, _, enviar) = Preparar(ViaDePrueba.Recordatorio, null);
        var original = new DbUpdateConcurrencyException("choque al aprobar");
        _unitOfWork.ExcepcionAlGuardar = original;
        _conversaciones.AlLeerAncla = n =>
        {
            if (n == 2) throw new InvalidOperationException("contacto@contraparte.es");
        };

        var excepcion = (await enviar.Should().ThrowAsync<DbUpdateConcurrencyException>()).Which;

        excepcion.Should().BeSameAs(original);
        var traza = _trazas.Entradas.Should().ContainSingle().Which;
        traza.Texto.Should().Contain(abierta.Id.ToString()).And.Contain(nameof(InvalidOperationException)).And.NotContain("contraparte");
        traza.Excepcion.Should().BeNull("su mensaje puede llevar datos");
        _graph.VecesEnviado.Should().Be(0);
    }

    private static void LlegaAtrasadoElCorreoDeOtroInterlocutor(Conversacion conversacion) =>
        conversacion.AgregarMensaje(DireccionMensaje.Entrante, CanalConversacion.Correo, "otro@contraparte.es", "<p>Hola</p>",
            DateTime.UtcNow.AddDays(-10.5), "msg-b");

    private async Task<RecordatorioPropuestoDto> VerPropuestaAsync(Conversacion conversacion, PropuestaRecordatorioConversacion propuesta)
    {
        var contexto = new ComunicacionesQueryContextFalso();
        contexto.ListaConversaciones.Add(conversacion);
        contexto.ListaMensajes.AddRange(conversacion.Mensajes);
        contexto.ListaPropuestasRecordatorioConversacion.Add(propuesta);
        return (await new ObtenerRecordatorioPropuestoConversacionQueryHandler(contexto, Alcance(), LecturaConVisibilidadPruebas.Sobre(contexto))
            .Handle(new ObtenerRecordatorioPropuestoConversacionQuery(conversacion.Id), CancellationToken.None))!;
    }

    private Task<Result> AprobarConAsync(Conversacion conversacion, RecordatorioPropuestoDto vista) => Aprobar().Handle(
        new AprobarRecordatorioConversacionCommand(conversacion.Id, vista.PropuestaId, "Hola", vista.VersionConversacion), CancellationToken.None);

    /// <summary>
    /// Con qué estado llega la propuesta a la base en cada guardado: lo que queda en la instancia sin guardar no cuenta.
    /// </summary>
    private List<EstadoPropuestaRecordatorio> EstadosEnCadaGuardado(PropuestaRecordatorioConversacion propuesta)
    {
        var estados = new List<EstadoPropuestaRecordatorio>();
        _unitOfWork.AlGuardar = () => estados.Add(propuesta.Estado);
        return estados;
    }

    public enum ViaDePrueba { Correo, WhatsApp, Migracion, Recordatorio }

    /// <summary>
    /// Una conversación del Cliente empresarial propio lista para enviar por <paramref name="via"/>, con su buzón o su línea
    /// dedicados a <paramref name="clienteDelBuzon"/> (null: generales).
    /// </summary>
    private (Conversacion Abierta, PropuestaRecordatorioConversacion? Propuesta, Func<Task<Result>> Enviar) Preparar(
        ViaDePrueba via, Guid? clienteDelBuzon)
    {
        Conversacion abierta;
        switch (via)
        {
            case ViaDePrueba.Correo:
                abierta = HiloCorreo(_clientePropio, Buzon(clienteDelBuzon).Id);
                _conversaciones.Agregar(abierta);
                return (abierta, null, () => Responder().Handle(
                    new ResponderConversacionCommand(abierta.Id, "<p>Hola</p>", abierta.Version), CancellationToken.None));
            case ViaDePrueba.WhatsApp:
                abierta = HiloWhatsApp(_clientePropio, Linea(clienteDelBuzon).Id, 1);
                _conversaciones.Agregar(abierta);
                return (abierta, null, () => ResponderWhatsApp().Handle(
                    new ResponderConversacionWhatsAppCommand(abierta.Id, "Hola", abierta.Version), CancellationToken.None));
            case ViaDePrueba.Migracion:
                Buzon(clienteDelBuzon);
                abierta = HiloWhatsApp(_clientePropio, Linea().Id, 30);
                _conversaciones.Agregar(abierta);
                return (abierta, null, () => Migrar().Handle(
                    new MigrarConversacionACorreoCommand(abierta.Id, "contacto@contraparte.es", "<p>Hola</p>"), CancellationToken.None));
            default:
                abierta = HiloCorreo(_clientePropio, Buzon(clienteDelBuzon).Id, fechaUtc: DateTime.UtcNow.AddDays(-11));
                var propuesta = EsperarYProponer(abierta);
                return (abierta, propuesta, () => Aprobar().Handle(
                    new AprobarRecordatorioConversacionCommand(abierta.Id, propuesta.Id, "Hola", abierta.Version), CancellationToken.None));
        }
    }

    [Fact]
    public async Task Con_cambios_propios_sin_guardar_y_otra_version_en_la_base_no_sale_nada()
    {
        var linea = Linea();
        var rastreada = HiloWhatsApp(_clientePropio, linea.Id, 1);
        _conversaciones.DejarDesfasada(rastreada, HiloWhatsApp(_clientePropio, linea.Id, 1));
        _conversaciones.ConCambiosPendientes.Add(rastreada.Id);

        var resultado = await ResponderWhatsApp().Handle(
            new ResponderConversacionWhatsAppCommand(rastreada.Id, "Hola", rastreada.Version), CancellationToken.None);

        NadaHaSalido(resultado, "Conversacion.CambiosSinGuardar");
    }

    [Fact]
    public async Task Recordatorio_decide_si_sigue_vigente_con_el_estado_guardado()
    {
        var (rastreada, propuesta) = EsperaConPropuesta();
        _conversaciones.DejarDesfasada(rastreada, new Conversacion("Documentación pendiente", clienteId: _clientePropio));
        var guardados = EstadosEnCadaGuardado(propuesta);

        var resultado = await Aprobar().Handle(
            new AprobarRecordatorioConversacionCommand(rastreada.Id, propuesta.Id, "Hola", rastreada.Version), CancellationToken.None);

        resultado.Error.Codigo.Should().Be("Recordatorio.YaNoAplica", "llegó la respuesta y el circuito no la había visto");
        guardados.Should().Equal([EstadoPropuestaRecordatorio.Descartada], "el descarte queda guardado");
        _conversaciones.Conversaciones.Single().Mensajes.Should().BeEmpty();
    }

    private sealed class InvalidadorQueCuenta : IInvalidadorAlcance
    {
        public int Veces { get; private set; }
        public void Invalidar() => Veces++;
    }

    private sealed class MemoQueCuenta : IMemoPorContexto
    {
        public int Veces { get; private set; }
        public void Invalidar() => Veces++;
    }

    private (Conversacion Rastreada, PropuestaRecordatorioConversacion Propuesta) EsperaConPropuesta()
    {
        var conversacion = new Conversacion("Documentación pendiente", clienteId: _clientePropio);
        return (conversacion, EsperarYProponer(conversacion));
    }

    private PropuestaRecordatorioConversacion EsperarYProponer(Conversacion conversacion)
    {
        conversacion.CambiarEstado(EstadoConversacion.EsperandoRespuestaExterna, DateTime.UtcNow.AddDays(-10)).EsExitoso.Should().BeTrue();
        _conversaciones.Agregar(conversacion);
        var propuesta = PropuestaRecordatorioConversacion.ProponerSiCorresponde(
            conversacion, DateTime.UtcNow, new CalendarioLaboralOperadorCae([]))!;
        _propuestas.Lista.Add(propuesta);
        return propuesta;
    }

    private sealed class PropuestasFalsas : IPropuestaRecordatorioConversacionRepository
    {
        public List<PropuestaRecordatorioConversacion> Lista { get; } = [];

        public Task<PropuestaRecordatorioConversacion?> ObtenerPorIdAsync(Guid id, CancellationToken cancellationToken = default) =>
            Task.FromResult(Lista.FirstOrDefault(p => p.Id == id));
    }
}