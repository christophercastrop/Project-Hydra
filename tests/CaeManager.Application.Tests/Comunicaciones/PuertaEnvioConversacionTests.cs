using CaeManager.Application.Common;
using CaeManager.Application.Comunicaciones.Commands.AprobarRecordatorioConversacion;
using CaeManager.Application.Comunicaciones.Commands.MigrarConversacionACorreo;
using CaeManager.Application.Comunicaciones.Commands.ResponderConversacion;
using CaeManager.Application.Comunicaciones.Commands.ResponderConversacionWhatsApp;
using CaeManager.Application.Integraciones;
using CaeManager.Application.Tests.Clientes;
using CaeManager.Application.Tests.Common;
using CaeManager.Application.Tests.Integraciones;
using CaeManager.Domain.Common;
using CaeManager.Domain.Comunicaciones;
using CaeManager.Domain.Integraciones;
using FluentAssertions;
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

    /// <summary>El Gestor CAE solo tiene Asignación de Cartera sobre <see cref="_clientePropio"/>.</summary>
    private AlcanceDatosServiceFalso Alcance() => new(tieneAccesoTotal: false, clienteIdsVisibles: [_clientePropio]);

    private ResponderConversacionCommandHandler Responder(bool remitenteSimulado = false) => new(
        _conversaciones, new ComunicacionesQueryContextFalso(), _conexiones, Alcance(), _graph, Acceso(), new FileStorageServiceFalso(),
        Options.Create(new ComunicacionesRemitenteOptions { PermitirRemitenteSimulado = remitenteSimulado }), _unitOfWork,
        NullLogger<ResponderConversacionCommandHandler>.Instance, _registro, new DescarteCambiosPendientesFalso());

    private ResponderConversacionWhatsAppCommandHandler ResponderWhatsApp() => new(
        _conversaciones, new ComunicacionesQueryContextFalso(), _conexiones, _lineas, Alcance(), _whatsApp, _unitOfWork,
        NullLogger<ResponderConversacionWhatsAppCommandHandler>.Instance, _registro, new DescarteCambiosPendientesFalso());

    private MigrarConversacionACorreoCommandHandler Migrar() => new(
        _conversaciones, new ComunicacionesQueryContextFalso(), _integraciones, _conexiones, Alcance(), _graph, Acceso(),
        new ResolucionParticipanteConversacionServiceFalso(), _unitOfWork, _registro);

    private AprobarRecordatorioConversacionCommandHandler Aprobar() => new(
        _conversaciones, _propuestas, Alcance(), Responder(remitenteSimulado: true), _unitOfWork, new DescarteCambiosPendientesFalso());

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

    private ConexionIntegracion Linea()
    {
        var conexion = new ConexionIntegracion("+34686543364", "Línea", proveedor: ProveedorIntegracion.WhatsApp);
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

        var resultado = await Responder().Handle(new ResponderConversacionCommand(rastreada.Id, "<p>Hola</p>"), CancellationToken.None);

        NadaHaSalido(resultado, "Conversacion.NoEncontrada");
    }

    [Fact]
    public async Task WhatsApp_reasignado_a_otro_Cliente_empresarial_por_otra_persona_no_sale()
    {
        var linea = Linea();
        var rastreada = HiloWhatsApp(_clientePropio, linea.Id, 1);
        _conversaciones.DejarDesfasada(rastreada, HiloWhatsApp(_clienteAjeno, linea.Id, 1));

        var resultado = await ResponderWhatsApp().Handle(
            new ResponderConversacionWhatsAppCommand(rastreada.Id, "Hola"), CancellationToken.None);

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
            new AprobarRecordatorioConversacionCommand(rastreada.Id, propuesta.Id, "Hola"), CancellationToken.None);

        NadaHaSalido(resultado, "Conversacion.NoEncontrada");
        propuesta.Estado.Should().Be(EstadoPropuestaRecordatorio.Pendiente, "la puerta va antes de Aprobar y de Descartar, que guardan");
        rastreada.Mensajes.Should().BeEmpty();
    }

    [Fact]
    public async Task WhatsApp_decide_la_ventana_con_el_ultimo_entrante_guardado()
    {
        var linea = Linea();
        var rastreada = HiloWhatsApp(_clientePropio, linea.Id, 30);
        _conversaciones.DejarDesfasada(rastreada, HiloWhatsApp(_clientePropio, linea.Id, 1));

        var resultado = await ResponderWhatsApp().Handle(
            new ResponderConversacionWhatsAppCommand(rastreada.Id, "Hola"), CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue("un entrante que el circuito no había visto reabrió la ventana de 24 horas");
        _whatsApp.EnviosRealizados.Should().ContainSingle();
    }

    [Fact]
    public async Task WhatsApp_sale_al_telefono_guardado_y_no_al_que_el_circuito_tenia()
    {
        var linea = Linea();
        var rastreada = HiloWhatsApp(_clientePropio, linea.Id, 1);
        _conversaciones.DejarDesfasada(rastreada, HiloWhatsApp(_clientePropio, linea.Id, 1, TelefonoNuevo));

        await ResponderWhatsApp().Handle(new ResponderConversacionWhatsAppCommand(rastreada.Id, "Hola"), CancellationToken.None);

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

        var resultado = await Responder().Handle(new ResponderConversacionCommand(rastreada.Id, "<p>Hola</p>"), CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue();
        _graph.UltimoMensajeExternoIdRespondido.Should().Be("msg-nuevo", "el destinatario de un /reply es quien escribió ese mensaje");
        guardada.Mensajes.Should().ContainSingle(m => m.Direccion == DireccionMensaje.Saliente);
        rastreada.Mensajes.Should().NotContain(m => m.Direccion == DireccionMensaje.Saliente,
            "guardar sobre la versión desfasada chocaría con el token de concurrencia después de haber enviado");
    }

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

        var resultado = await Responder().Handle(new ResponderConversacionCommand(abierta.Id, "<p>Hola</p>"), CancellationToken.None);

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
            new ResponderConversacionWhatsAppCommand(abierta.Id, "Hola"), CancellationToken.None);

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
        var handler = new ResponderConversacionWhatsAppCommandHandler(
            _conversaciones, new ComunicacionesQueryContextFalso(), _conexiones, _lineas, Alcance(), _whatsApp, _unitOfWork,
            NullLogger<ResponderConversacionWhatsAppCommandHandler>.Instance, _registro, new DescarteCambiosPendientesFalso(), invalidador);
        var invalidadoAlLeer = new List<int>();
        _conversaciones.AlLeerAncla = _ => invalidadoAlLeer.Add(invalidador.Veces);

        (await handler.Handle(new ResponderConversacionWhatsAppCommand(abierta.Id, "Hola"), CancellationToken.None)).EsExitoso.Should().BeTrue();

        invalidadoAlLeer.Should().Equal([0, 1], "al abrir ya lo invalidó el pipeline; antes de enviar lo invalida la puerta");
    }

    [Fact]
    public async Task Con_cambios_propios_sin_guardar_y_otra_version_en_la_base_no_sale_nada()
    {
        var linea = Linea();
        var rastreada = HiloWhatsApp(_clientePropio, linea.Id, 1);
        _conversaciones.DejarDesfasada(rastreada, HiloWhatsApp(_clientePropio, linea.Id, 1));
        _conversaciones.ConCambiosPendientes.Add(rastreada.Id);

        var resultado = await ResponderWhatsApp().Handle(
            new ResponderConversacionWhatsAppCommand(rastreada.Id, "Hola"), CancellationToken.None);

        NadaHaSalido(resultado, "Conversacion.CambioAntesDeEnviar");
    }

    [Fact]
    public async Task Recordatorio_decide_si_sigue_vigente_con_el_estado_guardado()
    {
        var (rastreada, propuesta) = EsperaConPropuesta();
        _conversaciones.DejarDesfasada(rastreada, new Conversacion("Documentación pendiente", clienteId: _clientePropio));

        var resultado = await Aprobar().Handle(
            new AprobarRecordatorioConversacionCommand(rastreada.Id, propuesta.Id, "Hola"), CancellationToken.None);

        resultado.Error.Codigo.Should().Be("Recordatorio.YaNoAplica", "llegó la respuesta y el circuito no la había visto");
        propuesta.Estado.Should().Be(EstadoPropuestaRecordatorio.Descartada);
        _conversaciones.Conversaciones.Single().Mensajes.Should().BeEmpty();
    }

    private sealed class InvalidadorQueCuenta : IInvalidadorAlcance
    {
        public int Veces { get; private set; }
        public void Invalidar() => Veces++;
    }

    private (Conversacion Rastreada, PropuestaRecordatorioConversacion Propuesta) EsperaConPropuesta()
    {
        var conversacion = new Conversacion("Documentación pendiente", clienteId: _clientePropio);
        conversacion.CambiarEstado(EstadoConversacion.EsperandoRespuestaExterna, DateTime.UtcNow.AddDays(-10)).EsExitoso.Should().BeTrue();
        _conversaciones.Agregar(conversacion);
        var propuesta = PropuestaRecordatorioConversacion.ProponerSiCorresponde(
            conversacion, DateTime.UtcNow, new CalendarioLaboralOperadorCae([]))!;
        _propuestas.Lista.Add(propuesta);
        return (conversacion, propuesta);
    }

    private sealed class PropuestasFalsas : IPropuestaRecordatorioConversacionRepository
    {
        public List<PropuestaRecordatorioConversacion> Lista { get; } = [];

        public Task<PropuestaRecordatorioConversacion?> ObtenerPorIdAsync(Guid id, CancellationToken cancellationToken = default) =>
            Task.FromResult(Lista.FirstOrDefault(p => p.Id == id));
    }
}