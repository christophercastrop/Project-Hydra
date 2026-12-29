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
            new FileStorageServiceFalso(), new FileStorageServiceFalso().ConApunte(), opciones, unitOfWork, NullLogger<ResponderConversacionCommandHandler>.Instance, new RegistroExportacionFalso(), new CaeManager.Application.Tests.Clientes.DescarteCambiosPendientesFalso(repositorio), MemoriasDePrueba.Crear(), new ActorAuditoriaFijoFalso(), new TenantActualFijoFalso(), new CaeManager.Application.Tests.Clientes.TransaccionDeComandoFalsa());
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
            new FileStorageServiceFalso(), new FileStorageServiceFalso().ConApunte(), opciones, unitOfWork, registro ?? NullLogger<ResponderConversacionCommandHandler>.Instance, new RegistroExportacionFalso(), new CaeManager.Application.Tests.Clientes.DescarteCambiosPendientesFalso(repositorio), MemoriasDePrueba.Crear(), new ActorAuditoriaFijoFalso(), new TenantActualFijoFalso(), new CaeManager.Application.Tests.Clientes.TransaccionDeComandoFalsa());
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
            new ResponderConversacionCommand(conversacion.Id, "<p>Ya está todo en regla.</p>", conversacion.Version), CancellationToken.None);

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
            new ResponderConversacionCommand(conversacion.Id, "<p>Ya está todo en regla.</p>", conversacion.Version), CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue();
        conversacion.Mensajes.Should().ContainSingle(m =>
            m.Direccion == DireccionMensaje.Saliente && m.CuerpoHtml == "<p>Ya está todo en regla.</p>")
            .Which.Remitente.Should().Be("equipo-cae@buzon-simulado.local")
            .And.Be(RemitentesSinEnvioReal.Simulado, "«Cómo se entra aquí» descarta por él lo que no salió de TALVEG");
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
            new ResponderConversacionCommand(conversacion.Id, "<p>Adjunto el formato.</p>", conversacion.Version, adjuntos), CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue();
        var mensaje = conversacion.Mensajes.Should().ContainSingle().Which;
        mensaje.Adjuntos.Should().ContainSingle(a => a.NombreArchivo == "formato-centro.pdf" && a.TamanoBytes == 3)
            .Which.FechaIngestaUtc.Should().BeNull("un adjunto que se envía no se ingiere: la lectura por Vega no lo lee (DN-K)");
    }

    public static TheoryData<string> NombresNoRegistrables() =>
        ["", "   ", new string('a', AdjuntoMensaje.LongitudMaximaNombreArchivo - 3) + ".pdf", "acta\0.pdf"];

    [Theory]
    [MemberData(nameof(NombresNoRegistrables))]
    public async Task Un_adjunto_cuyo_nombre_no_se_puede_registrar_no_sale_ni_se_guarda(string nombre)
    {
        var (conversacion, conexion, repositorio) = ConversacionConEntrante();
        var unitOfWork = new UnitOfWorkFalso();
        var graphClient = new Microsoft365GraphClientFalso();
        var handler = CrearHandlerConConexion(repositorio, conexion, unitOfWork, graphClient);
        var adjuntos = new[]
        {
            new AdjuntoParaEnviarDto("bueno.pdf", "application/pdf", [1]),
            new AdjuntoParaEnviarDto(nombre, "application/pdf", [1]),
        };

        var resultado = await handler.Handle(
            new ResponderConversacionCommand(conversacion.Id, "<p>Adjunto</p>", conversacion.Version, adjuntos), CancellationToken.None);

        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Codigo.Should().Be("Conversacion.AdjuntoNoRegistrable");
        resultado.Error.Mensaje.Should().Contain("2.º adjunto").And.Contain("Cambia el nombre del archivo por uno más corto");
        graphClient.VecesEnviado.Should().Be(0);
        conversacion.Mensajes.Should().ContainSingle(m => m.Direccion == DireccionMensaje.Entrante);
        unitOfWork.VecesGuardado.Should().Be(0);
    }

    [Fact]
    public async Task Con_remitente_simulado_un_nombre_que_no_se_puede_registrar_devuelve_fallo_y_no_persiste_nada()
    {
        var conversacion = new Conversacion("Duda sobre vigencia documental", clienteId: Guid.NewGuid());
        var repositorio = new ConversacionRepositorioFalso();
        repositorio.Agregar(conversacion);
        var unitOfWork = new UnitOfWorkFalso();
        var handler = CrearHandler(repositorio, unitOfWork, permitirRemitenteSimulado: true);
        var adjuntos = new[] { new AdjuntoParaEnviarDto(new string('a', 300), "application/pdf", [1]) };

        var resultado = await handler.Handle(
            new ResponderConversacionCommand(conversacion.Id, "<p>Adjunto</p>", conversacion.Version, adjuntos), CancellationToken.None);

        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Codigo.Should().Be("Conversacion.AdjuntoNoRegistrable");
        conversacion.Mensajes.Should().BeEmpty();
        unitOfWork.VecesGuardado.Should().Be(0);
    }

    [Fact]
    public async Task Un_nombre_con_la_longitud_maxima_sale_y_queda_en_el_hilo()
    {
        var (conversacion, conexion, repositorio) = ConversacionConEntrante();
        var graphClient = new Microsoft365GraphClientFalso();
        var handler = CrearHandlerConConexion(repositorio, conexion, new UnitOfWorkFalso(), graphClient);
        var nombre = new string('a', AdjuntoMensaje.LongitudMaximaNombreArchivo - 4) + ".pdf";

        var resultado = await handler.Handle(
            new ResponderConversacionCommand(
                conversacion.Id, "<p>Adjunto</p>", conversacion.Version, [new AdjuntoParaEnviarDto(nombre, "application/pdf", [1])]),
            CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue();
        graphClient.VecesEnviado.Should().Be(1);
        conversacion.Mensajes.Single(m => m.Direccion == DireccionMensaje.Saliente).Adjuntos.Should()
            .ContainSingle(a => a.NombreArchivo == nombre);
    }

    [Theory]
    [InlineData("acta.pdf", "acta.pdf")]
    [InlineData("  acta.pdf  ", "acta.pdf")]
    public async Task Un_adjunto_valido_sale_y_se_guarda_con_su_tipo_y_con_el_mismo_nombre(string recibido, string esperado)
    {
        var (conversacion, conexion, repositorio) = ConversacionConEntrante();
        var graphClient = new Microsoft365GraphClientFalso();
        var handler = CrearHandlerConConexion(repositorio, conexion, new UnitOfWorkFalso(), graphClient);

        var resultado = await handler.Handle(
            new ResponderConversacionCommand(
                conversacion.Id, "<p>Adjunto</p>", conversacion.Version, [new AdjuntoParaEnviarDto(recibido, "application/pdf", [1])]),
            CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue();
        var enviado = graphClient.UltimosAdjuntos.Should().ContainSingle().Which;
        enviado.NombreArchivo.Should().Be(esperado);
        enviado.TipoContenido.Should().Be("application/pdf");
        conversacion.Mensajes.Single(m => m.Direccion == DireccionMensaje.Saliente).Adjuntos.Should()
            .ContainSingle(a => a.NombreArchivo == esperado && a.TipoContenido == "application/pdf");
    }

    public static TheoryData<string> TiposDeContenidoNoRegistrables() =>
        ["", "   ", "application/" + new string('a', AdjuntoMensaje.LongitudMaximaTipoContenido), "application/\0pdf"];

    [Theory]
    [MemberData(nameof(TiposDeContenidoNoRegistrables))]
    public async Task Un_tipo_de_contenido_que_no_se_puede_registrar_se_normaliza_y_el_mismo_valor_sale_y_se_guarda(string tipo)
    {
        var (conversacion, conexion, repositorio) = ConversacionConEntrante();
        var graphClient = new Microsoft365GraphClientFalso();
        var handler = CrearHandlerConConexion(repositorio, conexion, new UnitOfWorkFalso(), graphClient);

        var resultado = await handler.Handle(
            new ResponderConversacionCommand(
                conversacion.Id, "<p>Adjunto</p>", conversacion.Version, [new AdjuntoParaEnviarDto("plano.dwg", tipo, [1])]),
            CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue();
        graphClient.UltimosAdjuntos.Should().ContainSingle()
            .Which.TipoContenido.Should().Be(AdjuntoMensaje.TipoContenidoPorDefecto);
        conversacion.Mensajes.Single(m => m.Direccion == DireccionMensaje.Saliente).Adjuntos.Should()
            .ContainSingle(a => a.TipoContenido == AdjuntoMensaje.TipoContenidoPorDefecto);
    }

    private static (Conversacion, ConexionIntegracion, ConversacionRepositorioFalso) ConversacionConEntrante()
    {
        var conexion = new ConexionIntegracion("cae@cliente.com", "Buzón CAE").Verificada();
        var conversacion = new Conversacion("Duda sobre vigencia documental");
        conversacion.AsociarConexion(conexion.Id, "graph-thread-1");
        conversacion.AgregarMensaje(DireccionMensaje.Entrante, CanalConversacion.Correo, "cliente@ejemplo.com", "<p>hola</p>", mensajeExternoId: "graph-msg-1");
        var repositorio = new ConversacionRepositorioFalso();
        repositorio.Agregar(conversacion);
        return (conversacion, conexion, repositorio);
    }

    [Fact]
    public async Task Devuelve_fallo_si_la_conversacion_no_existe()
    {
        var repositorio = new ConversacionRepositorioFalso();
        var unitOfWork = new UnitOfWorkFalso();
        var handler = CrearHandler(repositorio, unitOfWork);

        var resultado = await handler.Handle(
            new ResponderConversacionCommand(Guid.NewGuid(), "<p>Hola</p>", Guid.NewGuid()), CancellationToken.None);

        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Codigo.Should().Be("Conversacion.NoEncontrada");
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
            new ResponderConversacionCommand(conversacion.Id, "<p>Respuesta real</p>", conversacion.Version), CancellationToken.None);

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
            new ResponderConversacionCommand(conversacion.Id, "<p>Respuesta</p>", conversacion.Version), CancellationToken.None);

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
            new ResponderConversacionCommand(conversacion.Id, "<p>Respuesta</p>", conversacion.Version), CancellationToken.None);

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
            new FileStorageServiceFalso(), new FileStorageServiceFalso().ConApunte(), Options.Create(new ComunicacionesRemitenteOptions()), new UnitOfWorkFalso(),
            NullLogger<ResponderConversacionCommandHandler>.Instance, new RegistroExportacionFalso(), new CaeManager.Application.Tests.Clientes.DescarteCambiosPendientesFalso(repositorio), MemoriasDePrueba.Crear(), new ActorAuditoriaFijoFalso(), new TenantActualFijoFalso(), new CaeManager.Application.Tests.Clientes.TransaccionDeComandoFalsa());

        var resultado = await handler.Handle(
            new ResponderConversacionCommand(conversacion.Id, "<p>Respuesta real</p>", conversacion.Version), CancellationToken.None);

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
            new ResponderConversacionCommand(conversacion.Id, "<p>Respuesta real</p>", conversacion.Version), CancellationToken.None);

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
            new ResponderConversacionCommand(conversacion.Id, "<p>Respuesta real</p>", conversacion.Version), CancellationToken.None);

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
            new ResponderConversacionCommand(conversacion.Id, "<p>Respuesta real</p>", conversacion.Version), CancellationToken.None);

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
            new ResponderConversacionCommand(conversacion.Id, "<p>Respuesta real</p>", conversacion.Version), CancellationToken.None);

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
