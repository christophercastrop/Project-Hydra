using CaeManager.Application.Comunicaciones.Commands.ResponderConversacionWhatsApp;
using CaeManager.Application.Comunicaciones.Commands.VincularConversacion;
using CaeManager.Application.Common;
using CaeManager.Application.Tests.Clientes;
using CaeManager.Application.Tests.Integraciones;
using CaeManager.Domain.Comunicaciones;
using CaeManager.Domain.Integraciones;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace CaeManager.Application.Tests.Comunicaciones;

public class ResponderConversacionWhatsAppCommandHandlerTests
{
    private const string Telefono = "+34600111222";

    private readonly ConversacionRepositorioFalso _conversaciones = new();
    private readonly ConexionIntegracionRepositorioFalso _conexiones = new();
    private readonly LineaWhatsAppRepositorioFalso _lineas = new();
    private readonly WhatsAppCloudApiClientFalso _whatsApp = new();
    private readonly UnitOfWorkFalso _unitOfWork = new();

    private ResponderConversacionWhatsAppCommandHandler CrearHandler(
        IUnitOfWork? unitOfWork = null, ILogger<ResponderConversacionWhatsAppCommandHandler>? registro = null) =>
        new(_conversaciones, new ComunicacionesQueryContextFalso(), _conexiones, _lineas, new AlcanceDatosServiceFalso(), _whatsApp, unitOfWork ?? _unitOfWork,
            registro ?? NullLogger<ResponderConversacionWhatsAppCommandHandler>.Instance,
            new RegistroExportacionFalso(), new CaeManager.Application.Tests.Clientes.DescarteCambiosPendientesFalso());

    private Conversacion CrearConversacionConLinea(DateTime? ultimoEntranteUtc)
    {
        var conexion = new ConexionIntegracion("+34686543364", "Línea", proveedor: ProveedorIntegracion.WhatsApp);
        _conexiones.Agregar(conexion);
        _lineas.Agregar(new LineaWhatsApp(
            conexion.Id, "111222333", "waba-1", "+34686543364", "token", ModoAsignacionLinea.GestorFijo, Guid.NewGuid()));

        var conversacion = Conversacion.CrearWhatsApp(Telefono, conexion.Id, null, Guid.NewGuid());
        if (ultimoEntranteUtc is { } fecha)
            conversacion.AgregarMensaje(DireccionMensaje.Entrante, CanalConversacion.WhatsApp, Telefono, "Hola", fecha, "wamid.in");
        _conversaciones.Agregar(conversacion);
        return conversacion;
    }

    [Fact]
    public async Task Envia_y_persiste_el_saliente_con_su_wamid_dentro_de_la_ventana()
    {
        var conversacion = CrearConversacionConLinea(DateTime.UtcNow.AddHours(-1));

        var resultado = await CrearHandler().Handle(
            new ResponderConversacionWhatsAppCommand(conversacion.Id, "Te lo miro ahora"), CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue();
        _whatsApp.EnviosRealizados.Should().ContainSingle().Which.Telefono.Should().Be(Telefono);

        var saliente = conversacion.Mensajes.Single(m => m.Direccion == DireccionMensaje.Saliente);
        saliente.MensajeExternoId.Should().StartWith("wamid.enviado-");
        saliente.EstadoEntrega.Should().Be(EstadoEntregaMensaje.Enviado);
        _unitOfWork.VecesGuardado.Should().Be(1);
    }

    [Fact]
    public async Task Si_otra_persona_ya_contesto_no_llama_a_meta_hasta_que_se_relee_el_hilo()
    {
        var conversacion = CrearConversacionConLinea(DateTime.UtcNow.AddHours(-1));
        Guid[] vistosAntes = [.. conversacion.Mensajes.Select(m => m.Id)];
        conversacion.AgregarMensaje(DireccionMensaje.Saliente, CanalConversacion.WhatsApp, "+34686543364", "La primera");

        var sinVerla = await CrearHandler().Handle(
            new ResponderConversacionWhatsAppCommand(conversacion.Id, "La segunda", MensajesVistos: vistosAntes), CancellationToken.None);

        sinVerla.Error.Codigo.Should().Be(CaeManager.Application.Comunicaciones.RespuestasSinVer.Codigo);
        _whatsApp.EnviosRealizados.Should().BeEmpty();

        (await CrearHandler().Handle(
            new ResponderConversacionWhatsAppCommand(conversacion.Id, "La segunda", MensajesVistos: [.. conversacion.Mensajes.Select(m => m.Id)]), CancellationToken.None))
            .EsExitoso.Should().BeTrue();
        _whatsApp.EnviosRealizados.Should().ContainSingle();
    }

    /// <summary>
    /// Ana y Bea tienen abierto el mismo hilo de WhatsApp. Ana lo vincula con otro y contesta allí; Bea, que sigue viendo el
    /// de origen, pulsa Enviar. El origen se ha quedado sin mensajes: contar respuestas no basta para saber que ya se contestó.
    /// </summary>
    [Fact]
    public async Task Si_otra_persona_vinculo_el_hilo_no_sale_nada_desde_la_pantalla_abierta_del_origen()
    {
        var clienteId = Guid.NewGuid();
        var origen = CrearConversacionConLinea(DateTime.UtcNow.AddHours(-1));
        origen.AsignarCliente(clienteId);
        var destino = new Conversacion("Consulta por correo", clienteId);
        _conversaciones.Agregar(destino);
        Guid[] vistosPorBea = [.. origen.Mensajes.Select(m => m.Id)];

        (await new VincularConversacionCommandHandler(
                _conversaciones, new EventoConversacionRepositorioFalso(), new AlcanceDatosServiceFalso(), _unitOfWork)
            .Handle(new VincularConversacionCommand(origen.Id, destino.Id), CancellationToken.None)).EsExitoso.Should().BeTrue();
        destino.AgregarMensaje(DireccionMensaje.Saliente, CanalConversacion.Correo, "ana@ejemplo.test", "La de Ana");

        var resultado = await CrearHandler().Handle(
            new ResponderConversacionWhatsAppCommand(origen.Id, "La de Bea", MensajesVistos: vistosPorBea), CancellationToken.None);

        resultado.EsFallido.Should().BeTrue("el contacto ya tiene la respuesta de Ana");
        resultado.Error.Codigo.Should().Be(CaeManager.Application.Comunicaciones.RespuestasSinVer.Codigo);
        _whatsApp.EnviosRealizados.Should().BeEmpty();
    }

    [Fact]
    public async Task Bloquea_el_envio_fuera_de_la_ventana_de_24_horas_sin_llamar_a_meta()
    {
        var conversacion = CrearConversacionConLinea(DateTime.UtcNow.AddHours(-25));

        var resultado = await CrearHandler().Handle(
            new ResponderConversacionWhatsAppCommand(conversacion.Id, "Llego tarde"), CancellationToken.None);

        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Codigo.Should().Be("ConversacionWhatsApp.FueraDeVentana");
        _whatsApp.EnviosRealizados.Should().BeEmpty();
        _unitOfWork.VecesGuardado.Should().Be(0);
    }

    [Fact]
    public async Task Un_fallo_de_meta_no_deja_mensaje_fantasma()
    {
        var conversacion = CrearConversacionConLinea(DateTime.UtcNow.AddHours(-1));
        _whatsApp.FallarEnvios = true;

        var resultado = await CrearHandler().Handle(
            new ResponderConversacionWhatsAppCommand(conversacion.Id, "Hola"), CancellationToken.None);

        resultado.EsFallido.Should().BeTrue();
        conversacion.Mensajes.Should().NotContain(m => m.Direccion == DireccionMensaje.Saliente);
        _unitOfWork.VecesGuardado.Should().Be(0);
    }

    [Fact]
    public async Task Rechaza_una_conversacion_que_no_es_de_whatsapp()
    {
        var conversacion = new Conversacion("Correo normal");
        _conversaciones.Agregar(conversacion);

        var resultado = await CrearHandler().Handle(
            new ResponderConversacionWhatsAppCommand(conversacion.Id, "Hola"), CancellationToken.None);

        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Codigo.Should().Be("ConversacionWhatsApp.CanalIncorrecto");
    }

    [Fact]
    public async Task Rechaza_el_envio_si_la_linea_esta_deshabilitada()
    {
        var conversacion = CrearConversacionConLinea(DateTime.UtcNow.AddHours(-1));
        _conexiones.Conexiones.Single().Deshabilitar();

        var resultado = await CrearHandler().Handle(
            new ResponderConversacionWhatsAppCommand(conversacion.Id, "Hola"), CancellationToken.None);

        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Codigo.Should().Be("ConversacionWhatsApp.LineaNoDisponible");
        _whatsApp.EnviosRealizados.Should().BeEmpty();
    }

    /// <summary>
    /// Auditoría módulo 6: si Meta ya aceptó el envío y el guardado local
    /// falla después, devolver un fallo invitaría a reintentar — y un
    /// reintento reenviaría el texto de verdad, esta vez duplicado.
    /// </summary>
    [Fact]
    public async Task Si_meta_acepto_el_envio_y_el_guardado_falla_devuelve_exito_y_registra_sin_datos_personales()
    {
        var registro = new RegistroQueCapturaTodo<ResponderConversacionWhatsAppCommandHandler>();
        var conversacion = CrearConversacionConLinea(DateTime.UtcNow.AddHours(-1));

        var resultado = await CrearHandler(new UnitOfWorkQueFallaFalso(), registro).Handle(
            new ResponderConversacionWhatsAppCommand(conversacion.Id, "Te lo miro ahora"), CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue("el mensaje ya salió de verdad por WhatsApp — un fallo aquí llevaría a reenviarlo duplicado");
        _whatsApp.EnviosRealizados.Should().ContainSingle();
        registro.DebeEstarLimpioDeDatosPersonales("persona@ejemplo.test");
        registro.Entradas.Should().ContainSingle(e => e.Nivel == LogLevel.Error).Which.Contenido.Should()
            .Contain($"El mensaje se envió por WhatsApp pero no se pudo registrar localmente en la conversación {conversacion.Id}. Requiere reconciliación manual.")
            .And.Contain($"ConversacionId={conversacion.Id}")
            .And.Contain("Diagnostico=InvalidOperationException");
    }

    private sealed class UnitOfWorkQueFallaFalso : IUnitOfWork
    {
        public Task<int> SaveChangesAsync(CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("Fallo de guardado del mensaje de persona@ejemplo.test.");
    }
}
