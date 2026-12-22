using CaeManager.Application.Common;
using CaeManager.Application.Comunicaciones;
using CaeManager.Application.Comunicaciones.Commands.ResponderConversacion;
using CaeManager.Application.Integraciones;
using CaeManager.Application.Tests.Clientes;
using CaeManager.Application.Tests.Common;
using CaeManager.Application.Tests.Integraciones;
using CaeManager.Domain.Comunicaciones;
using CaeManager.Domain.Integraciones;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace CaeManager.Application.Tests.Comunicaciones;

public class ResponderConversacionCommandHandlerTests
{
    private static ResponderConversacionCommandHandler CrearHandler(
        ConversacionRepositorioFalso repositorio, IUnitOfWork unitOfWork, bool permitirRemitenteSimulado = false)
    {
        var graphClient = new Microsoft365GraphClientFalso();
        var accesoGraph = new AccesoGraphService(new CredencialIntegracionRepositorioFalso(), graphClient);
        var opciones = Options.Create(new ComunicacionesRemitenteOptions { PermitirRemitenteSimulado = permitirRemitenteSimulado });
        return new ResponderConversacionCommandHandler(
            repositorio, new ComunicacionesQueryContextFalso(), new ConexionIntegracionRepositorioFalso(), new AlcanceDatosServiceFalso(), graphClient, accesoGraph,
            new FileStorageServiceFalso(), opciones, unitOfWork, NullLogger<ResponderConversacionCommandHandler>.Instance, new RegistroExportacionFalso(), new CaeManager.Application.Tests.Clientes.DescarteCambiosPendientesFalso());
    }

    private static ResponderConversacionCommandHandler CrearHandlerConConexion(
        ConversacionRepositorioFalso repositorio, ConexionIntegracion conexion, IUnitOfWork unitOfWork,
        Microsoft365GraphClientFalso? graphClient = null, bool noOperativaEnBase = false,
        ILogger<ResponderConversacionCommandHandler>? registro = null)
    {
        graphClient ??= new Microsoft365GraphClientFalso();
        var conexionRepositorio = new ConexionIntegracionRepositorioFalso();
        conexionRepositorio.Agregar(conexion);
        if (noOperativaEnBase)
            conexionRepositorio.NoOperativasEnBase.Add(conexion.Id);
        var credencialRepositorio = new CredencialIntegracionRepositorioFalso();
        credencialRepositorio.Agregar(new CredencialIntegracion(conexion.Id, "refresh-token"));
        var accesoGraph = new AccesoGraphService(credencialRepositorio, graphClient);
        var opciones = Options.Create(new ComunicacionesRemitenteOptions());
        return new ResponderConversacionCommandHandler(
            repositorio, new ComunicacionesQueryContextFalso(), conexionRepositorio, new AlcanceDatosServiceFalso(), graphClient, accesoGraph,
            new FileStorageServiceFalso(), opciones, unitOfWork, registro ?? NullLogger<ResponderConversacionCommandHandler>.Instance, new RegistroExportacionFalso(), new CaeManager.Application.Tests.Clientes.DescarteCambiosPendientesFalso());
    }

    [Fact]
    public async Task Sin_conexion_y_sin_permitir_remitente_simulado_devuelve_fallo_y_no_persiste_nada()
    {
        var conversacion = new Conversacion("Duda sobre vigencia documental", clienteId: Guid.NewGuid());
        var repositorio = new ConversacionRepositorioFalso();
        repositorio.Agregar(conversacion);
        var unitOfWork = new UnitOfWorkFalso();
        var handler = CrearHandler(repositorio, unitOfWork);

        var resultado = await handler.Handle(
            new ResponderConversacionCommand(conversacion.Id, "<p>Ya está todo en regla.</p>"), CancellationToken.None);

        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Codigo.Should().Be("Conversacion.SinBuzonConectado");
        conversacion.Mensajes.Should().BeEmpty();
        unitOfWork.VecesGuardado.Should().Be(0);
    }

    [Fact]
    public async Task Con_remitente_simulado_permitido_agrega_mensaje_saliente_y_actualiza_fecha_ultimo_mensaje()
    {
        var conversacion = new Conversacion("Duda sobre vigencia documental", clienteId: Guid.NewGuid());
        var repositorio = new ConversacionRepositorioFalso();
        repositorio.Agregar(conversacion);
        var unitOfWork = new UnitOfWorkFalso();
        var handler = CrearHandler(repositorio, unitOfWork, permitirRemitenteSimulado: true);

        var resultado = await handler.Handle(
            new ResponderConversacionCommand(conversacion.Id, "<p>Ya está todo en regla.</p>"), CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue();
        conversacion.Mensajes.Should().ContainSingle(m =>
            m.Direccion == DireccionMensaje.Saliente && m.CuerpoHtml == "<p>Ya está todo en regla.</p>");
        unitOfWork.VecesGuardado.Should().Be(1);
    }

    [Fact]
    public async Task Con_remitente_simulado_permitido_guarda_los_adjuntos_en_el_mensaje_saliente()
    {
        var conversacion = new Conversacion("Duda sobre vigencia documental", clienteId: Guid.NewGuid());
        var repositorio = new ConversacionRepositorioFalso();
        repositorio.Agregar(conversacion);
        var unitOfWork = new UnitOfWorkFalso();
        var handler = CrearHandler(repositorio, unitOfWork, permitirRemitenteSimulado: true);
        var adjuntos = new[] { new AdjuntoParaEnviarDto("formato-centro.pdf", "application/pdf", [1, 2, 3]) };

        var resultado = await handler.Handle(
            new ResponderConversacionCommand(conversacion.Id, "<p>Adjunto el formato.</p>", adjuntos), CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue();
        var mensaje = conversacion.Mensajes.Should().ContainSingle().Which;
        mensaje.Adjuntos.Should().ContainSingle(a => a.NombreArchivo == "formato-centro.pdf" && a.TamanoBytes == 3)
            .Which.FechaIngestaUtc.Should().BeNull("un adjunto que se envía no se ingiere: la lectura por Vega no lo lee (DN-K)");
    }

    [Fact]
    public async Task Devuelve_fallo_si_la_conversacion_no_existe()
    {
        var repositorio = new ConversacionRepositorioFalso();
        var unitOfWork = new UnitOfWorkFalso();
        var handler = CrearHandler(repositorio, unitOfWork);

        var resultado = await handler.Handle(
            new ResponderConversacionCommand(Guid.NewGuid(), "<p>Hola</p>"), CancellationToken.None);

        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Codigo.Should().Be("Conversacion.NoEncontrada");
        unitOfWork.VecesGuardado.Should().Be(0);
    }

    [Fact]
    public async Task Si_otra_persona_ya_contesto_no_sale_nada_hasta_que_se_relee_el_hilo()
    {
        var conversacion = new Conversacion("Duda sobre vigencia documental", clienteId: Guid.NewGuid());
        conversacion.AgregarMensaje(DireccionMensaje.Saliente, CanalConversacion.Correo, "equipo@ejemplo.com", "<p>La primera.</p>");
        var repositorio = new ConversacionRepositorioFalso();
        repositorio.Agregar(conversacion);
        var unitOfWork = new UnitOfWorkFalso();
        var handler = CrearHandler(repositorio, unitOfWork, permitirRemitenteSimulado: true);

        var sinVerla = await handler.Handle(
            new ResponderConversacionCommand(conversacion.Id, "<p>La segunda.</p>", MensajesVistos: []), CancellationToken.None);

        sinVerla.Error.Codigo.Should().Be(RespuestasSinVer.Codigo);
        conversacion.Mensajes.Should().ContainSingle();
        unitOfWork.VecesGuardado.Should().Be(0);

        var trasLeerla = await handler.Handle(
            new ResponderConversacionCommand(conversacion.Id, "<p>La segunda.</p>", MensajesVistos: [.. conversacion.Mensajes.Select(m => m.Id)]), CancellationToken.None);

        trasLeerla.EsExitoso.Should().BeTrue();
        conversacion.Mensajes.Should().HaveCount(2);
    }

    [Fact]
    public async Task Si_el_hilo_se_quedo_sin_los_mensajes_mostrados_no_sale_nada()
    {
        var conversacion = new Conversacion("Duda sobre vigencia documental", clienteId: Guid.NewGuid());
        conversacion.AgregarMensaje(DireccionMensaje.Entrante, CanalConversacion.Correo, "cliente@ejemplo.com", "<p>Hola.</p>");
        var repositorio = new ConversacionRepositorioFalso();
        repositorio.Agregar(conversacion);
        repositorio.MensajesEnLaBase[conversacion.Id] = [];
        var unitOfWork = new UnitOfWorkFalso();

        var resultado = await CrearHandler(repositorio, unitOfWork, permitirRemitenteSimulado: true).Handle(
            new ResponderConversacionCommand(conversacion.Id, "<p>Respuesta.</p>", MensajesVistos: [.. conversacion.Mensajes.Select(m => m.Id)]),
            CancellationToken.None);

        resultado.Error.Codigo.Should().Be(RespuestasSinVer.Codigo);
        conversacion.Mensajes.Should().ContainSingle();
        unitOfWork.VecesGuardado.Should().Be(0);
    }

    [Fact]
    public async Task Con_conexion_real_envia_por_Graph_y_persiste_el_mensaje_sin_mensajeExternoId()
    {
        var conexion = new ConexionIntegracion("cae@cliente.com", "Buzón CAE").Verificada();
        var conversacion = new Conversacion("Duda sobre vigencia documental");
        conversacion.AsociarConexion(conexion.Id, "graph-thread-1");
        conversacion.AgregarMensaje(DireccionMensaje.Entrante, CanalConversacion.Correo, "cliente@ejemplo.com", "<p>hola</p>", mensajeExternoId: "graph-msg-1");
        var repositorio = new ConversacionRepositorioFalso();
        repositorio.Agregar(conversacion);
        var unitOfWork = new UnitOfWorkFalso();
        var graphClient = new Microsoft365GraphClientFalso();
        var handler = CrearHandlerConConexion(repositorio, conexion, unitOfWork, graphClient);

        var resultado = await handler.Handle(
            new ResponderConversacionCommand(conversacion.Id, "<p>Respuesta real</p>"), CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue();
        graphClient.UltimoMensajeExternoIdRespondido.Should().Be("graph-msg-1");
        conversacion.Mensajes.Should().Contain(m =>
            m.Direccion == DireccionMensaje.Saliente && m.Remitente == "cae@cliente.com" && m.MensajeExternoId == null);
        unitOfWork.VecesGuardado.Should().Be(1);
    }

    /// <summary>Sin la identidad del buzón verificada en la ventana no se sabe qué buzón responde hoy a su dirección: no sale nada.</summary>
    [Fact]
    public async Task Con_la_identidad_del_buzon_sin_verificar_no_responde_y_lo_dice()
    {
        var conexion = new ConexionIntegracion("cae@cliente.com", "Buzón CAE");
        conexion.FijarIdentidadBuzon("inbox-cae");
        conexion.MarcarIdentidadVerificada(DateTime.UtcNow - ConexionIntegracion.VentanaVerificacionIdentidad - TimeSpan.FromMinutes(1));
        var conversacion = new Conversacion("Duda sobre vigencia documental");
        conversacion.AsociarConexion(conexion.Id, "graph-thread-1");
        conversacion.AgregarMensaje(DireccionMensaje.Entrante, CanalConversacion.Correo, "cliente@ejemplo.com", "<p>hola</p>", mensajeExternoId: "graph-msg-1");
        var repositorio = new ConversacionRepositorioFalso();
        repositorio.Agregar(conversacion);
        var unitOfWork = new UnitOfWorkFalso();
        var graphClient = new Microsoft365GraphClientFalso();
        var handler = CrearHandlerConConexion(repositorio, conexion, unitOfWork, graphClient);

        var resultado = await handler.Handle(
            new ResponderConversacionCommand(conversacion.Id, "<p>Respuesta</p>"), CancellationToken.None);

        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Codigo.Should().Be(CaeManager.Application.Integraciones.ErroresBuzonSinVerificar.Codigo);
        graphClient.UltimoMensajeExternoIdRespondido.Should().BeNull();
        unitOfWork.VecesGuardado.Should().Be(0);
    }

    /// <summary>Puerta justo antes de enviar: otro proceso pasó la conexión a ConError entre la carga y el envío.</summary>
    [Fact]
    public async Task Si_la_conexion_dejo_de_estar_operativa_en_la_base_antes_del_envio_no_responde()
    {
        var conexion = new ConexionIntegracion("cae@operador.test", "Buzón CAE").Verificada();
        var conversacion = new Conversacion("Duda sobre vigencia documental");
        conversacion.AsociarConexion(conexion.Id, "graph-thread-1");
        conversacion.AgregarMensaje(DireccionMensaje.Entrante, CanalConversacion.Correo, "contacto@tenant.com", "<p>hola</p>", mensajeExternoId: "graph-msg-1");
        var repositorio = new ConversacionRepositorioFalso();
        repositorio.Agregar(conversacion);
        var unitOfWork = new UnitOfWorkFalso();
        var graphClient = new Microsoft365GraphClientFalso();
        var handler = CrearHandlerConConexion(repositorio, conexion, unitOfWork, graphClient, noOperativaEnBase: true);

        var resultado = await handler.Handle(
            new ResponderConversacionCommand(conversacion.Id, "<p>Respuesta</p>"), CancellationToken.None);

        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Codigo.Should().Be(CaeManager.Application.Integraciones.ErroresBuzonSinVerificar.Codigo);
        graphClient.VecesEnviado.Should().Be(0);
        graphClient.UltimoMensajeExternoIdRespondido.Should().BeNull();
    }

    /// <summary>Un buzón compartido no tiene credencial: la respuesta sale por su dirección y con el token de aplicación de su directorio.</summary>
    [Fact]
    public async Task Con_un_buzon_compartido_responde_por_su_direccion_y_con_el_token_de_aplicacion_del_directorio()
    {
        var directorio = Guid.NewGuid().ToString("D");
        var conexion = ConexionIntegracion.CrearBuzonCompartido("piloto@tenant.com", "Buzón piloto", directorio, Guid.NewGuid()).Verificada();
        var conversacion = new Conversacion("Duda sobre vigencia documental");
        conversacion.AsociarConexion(conexion.Id, "graph-thread-1");
        conversacion.AgregarMensaje(DireccionMensaje.Entrante, CanalConversacion.Correo, "cliente@ejemplo.com", "<p>hola</p>", mensajeExternoId: "graph-msg-1");
        var repositorio = new ConversacionRepositorioFalso();
        repositorio.Agregar(conversacion);
        var conexionRepositorio = new ConexionIntegracionRepositorioFalso();
        conexionRepositorio.Agregar(conexion);
        var graphClient = new Microsoft365GraphClientFalso();
        var handler = new ResponderConversacionCommandHandler(
            repositorio, new ComunicacionesQueryContextFalso(), conexionRepositorio, new AlcanceDatosServiceFalso(), graphClient,
            new AccesoGraphService(new CredencialIntegracionRepositorioFalso(), graphClient),
            new FileStorageServiceFalso(), Options.Create(new ComunicacionesRemitenteOptions()), new UnitOfWorkFalso(),
            NullLogger<ResponderConversacionCommandHandler>.Instance, new RegistroExportacionFalso(), new CaeManager.Application.Tests.Clientes.DescarteCambiosPendientesFalso());

        var resultado = await handler.Handle(
            new ResponderConversacionCommand(conversacion.Id, "<p>Respuesta real</p>"), CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue();
        graphClient.BuzonesUsados.Should().ContainSingle().Which.Should().Be(new BuzonGraph("piloto@tenant.com", true));
        graphClient.DirectoriosConTokenDeAplicacion.Should().Equal(directorio);
        graphClient.VecesRefrescado.Should().Be(0, "no hay token delegado que refrescar");
        graphClient.UltimoMensajeExternoIdRespondido.Should().Be("graph-msg-1");
    }

    [Fact]
    public async Task Con_conexion_deshabilitada_devuelve_fallo_y_no_persiste_nada()
    {
        var conexion = new ConexionIntegracion("cae@cliente.com", "Buzón CAE").Verificada();
        conexion.Deshabilitar();
        var conversacion = new Conversacion("Duda sobre vigencia documental");
        conversacion.AsociarConexion(conexion.Id, "graph-thread-1");
        conversacion.AgregarMensaje(DireccionMensaje.Entrante, CanalConversacion.Correo, "cliente@ejemplo.com", "<p>hola</p>", mensajeExternoId: "graph-msg-1");
        var repositorio = new ConversacionRepositorioFalso();
        repositorio.Agregar(conversacion);
        var unitOfWork = new UnitOfWorkFalso();
        var handler = CrearHandlerConConexion(repositorio, conexion, unitOfWork);

        var resultado = await handler.Handle(
            new ResponderConversacionCommand(conversacion.Id, "<p>Respuesta real</p>"), CancellationToken.None);

        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Codigo.Should().Be("Conversacion.ConexionNoDisponible");
        conversacion.Mensajes.Should().HaveCount(1);
        unitOfWork.VecesGuardado.Should().Be(0);
    }

    [Fact]
    public async Task Sin_mensaje_entrante_previo_devuelve_fallo()
    {
        var conexion = new ConexionIntegracion("cae@cliente.com", "Buzón CAE").Verificada();
        var conversacion = new Conversacion("Duda sobre vigencia documental");
        conversacion.AsociarConexion(conexion.Id, "graph-thread-1");
        var repositorio = new ConversacionRepositorioFalso();
        repositorio.Agregar(conversacion);
        var unitOfWork = new UnitOfWorkFalso();
        var handler = CrearHandlerConConexion(repositorio, conexion, unitOfWork);

        var resultado = await handler.Handle(
            new ResponderConversacionCommand(conversacion.Id, "<p>Respuesta real</p>"), CancellationToken.None);

        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Codigo.Should().Be("Conversacion.SinMensajeOrigen");
        unitOfWork.VecesGuardado.Should().Be(0);
    }

    [Fact]
    public async Task Si_el_envio_por_Graph_falla_no_persiste_un_mensaje_fantasma()
    {
        var conexion = new ConexionIntegracion("cae@cliente.com", "Buzón CAE").Verificada();
        var conversacion = new Conversacion("Duda sobre vigencia documental");
        conversacion.AsociarConexion(conexion.Id, "graph-thread-1");
        conversacion.AgregarMensaje(DireccionMensaje.Entrante, CanalConversacion.Correo, "cliente@ejemplo.com", "<p>hola</p>", mensajeExternoId: "graph-msg-1");
        var repositorio = new ConversacionRepositorioFalso();
        repositorio.Agregar(conversacion);
        var unitOfWork = new UnitOfWorkFalso();
        var graphClient = new Microsoft365GraphClientFalso { FallaEnvio = true };
        var handler = CrearHandlerConConexion(repositorio, conexion, unitOfWork, graphClient);

        var resultado = await handler.Handle(
            new ResponderConversacionCommand(conversacion.Id, "<p>Respuesta real</p>"), CancellationToken.None);

        resultado.EsFallido.Should().BeTrue();
        conversacion.Mensajes.Should().HaveCount(1);
        unitOfWork.VecesGuardado.Should().Be(0);
    }

    /// <summary>
    /// Auditoría módulo 6: si Graph ya aceptó el envío y el guardado local
    /// falla después, devolver un fallo invitaría a reintentar — y un
    /// reintento volvería a enviar el mensaje de verdad, esta vez duplicado.
    /// El handler admite el envío como éxito y registra un diagnóstico sin datos personales.
    /// </summary>
    [Fact]
    public async Task Si_el_envio_por_Graph_tuvo_exito_y_el_guardado_falla_devuelve_exito_y_registra_sin_datos_personales()
    {
        var registro = new RegistroQueCapturaTodo<ResponderConversacionCommandHandler>();
        var conexion = new ConexionIntegracion("cae@cliente.com", "Buzón CAE").Verificada();
        var conversacion = new Conversacion("Duda sobre vigencia documental");
        conversacion.AsociarConexion(conexion.Id, "graph-thread-1");
        conversacion.AgregarMensaje(DireccionMensaje.Entrante, CanalConversacion.Correo, "cliente@ejemplo.com", "<p>hola</p>", mensajeExternoId: "graph-msg-1");
        var repositorio = new ConversacionRepositorioFalso();
        repositorio.Agregar(conversacion);
        var handler = CrearHandlerConConexion(repositorio, conexion, new UnitOfWorkQueFallaFalso(), registro: registro);

        var resultado = await handler.Handle(
            new ResponderConversacionCommand(conversacion.Id, "<p>Respuesta real</p>"), CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue("el mensaje ya salió de verdad por Graph — un fallo aquí llevaría a reenviarlo duplicado");
        registro.DebeEstarLimpioDeDatosPersonales("persona@ejemplo.test");
        registro.Entradas.Should().ContainSingle(e => e.Nivel == LogLevel.Error).Which.Contenido.Should()
            .Contain($"El mensaje se envió por Graph pero no se pudo registrar localmente en la conversación {conversacion.Id}. Requiere reconciliación manual.")
            .And.Contain($"ConversacionId={conversacion.Id}")
            .And.Contain("Diagnostico=InvalidOperationException");
    }

    private sealed class UnitOfWorkQueFallaFalso : IUnitOfWork
    {
        public Task<int> SaveChangesAsync(CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("Fallo de guardado del mensaje de persona@ejemplo.test.");
    }
}
