using CaeManager.Application.Common;
using CaeManager.Application.Common.Archivos;
using CaeManager.Application.Comunicaciones.Commands.EnviarMensajeNuevo;
using CaeManager.Application.Integraciones;
using CaeManager.Application.Tests.Clientes;
using CaeManager.Application.Tests.Common;
using CaeManager.Application.Tests.Integraciones;
using CaeManager.Application.Tests.Reclamaciones;
using CaeManager.Application.Tests.Soporte;
using CaeManager.Domain.Common;
using CaeManager.Domain.Comunicaciones;
using CaeManager.Domain.Integraciones;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace CaeManager.Application.Tests.Comunicaciones;

public class EnviarMensajeNuevoCommandHandlerTests
{
    private readonly RegistroQueCapturaTodo<EnviarMensajeNuevoCommandHandler> _trazas = new();

    internal (EnviarMensajeNuevoCommandHandler Handler, ConversacionRepositorioFalso Conversaciones, Microsoft365GraphClientFalso GraphClient) CrearHandler(
        ConexionIntegracion conexion, bool noOperativaEnBase = false, Action<ConexionIntegracionRepositorioFalso>? configurarRepositorio = null,
        IAlcanceDatosService? alcance = null, MemoriasDeAutorizacion? memorias = null, RegistroExportacionFalso? registroSalida = null,
        CredencialIntegracionRepositorioFalso? credenciales = null, RegistroArchivosPendientesFalso? apuntes = null, IFileStorageService? almacen = null)
    {
        var conexionRepositorio = new ConexionIntegracionRepositorioFalso();
        conexionRepositorio.Agregar(conexion);
        if (noOperativaEnBase)
            conexionRepositorio.NoOperativasEnBase.Add(conexion.Id);
        configurarRepositorio?.Invoke(conexionRepositorio);
        var credencialRepositorio = credenciales ?? new CredencialIntegracionRepositorioFalso();
        credencialRepositorio.Agregar(new CredencialIntegracion(conexion.Id, "refresh-token"));
        var graphClient = new Microsoft365GraphClientFalso();
        var accesoGraph = new AccesoGraphService(credencialRepositorio, graphClient);
        var conversaciones = new ConversacionRepositorioFalso();
        var unitOfWork = new UnitOfWorkFalso();

        registroSalida ??= new RegistroExportacionFalso();
        var handler = new EnviarMensajeNuevoCommandHandler(
            conexionRepositorio, conversaciones, new ComunicacionesQueryContextFalso(), alcance ?? new AlcanceDatosServiceFalso(),
            new CaeManager.Application.Common.InvalidadorAlcanceInerte(), memorias ?? MemoriasDePrueba.Crear(), graphClient, accesoGraph,
            almacen ?? new FileStorageServiceFalso(), new FileStorageServiceFalso().ConApunte(apuntes), new ResolucionParticipanteConversacionServiceFalso(), unitOfWork, registroSalida,
            new(registroSalida, new ActorAuditoriaFijoFalso(), new TenantActualFijoFalso()),
            new ActorAuditoriaFijoFalso(), new TenantActualFijoFalso(), new DescarteCambiosPendientesFalso(conversaciones), new TransaccionDeComandoFalsa(),
            _trazas);

        return (handler, conversaciones, graphClient);
    }

    private sealed class RechazoAntivirus(ResultadoAntivirus motivo) : FileStorageServiceFalso, IFileStorageService
    {
        public Task ExigirAnalisisAsync(Stream contenido, CancellationToken cancellationToken) =>
            throw new AnalisisAntivirusException(motivo);
    }

    [Theory]
    [InlineData(ResultadoAntivirus.Deteccion, "Conversacion.AdjuntoRechazado")]
    [InlineData(ResultadoAntivirus.Indisponible, "Conversacion.AntivirusIndisponible")]
    public async Task Antivirus_de_adjuntos_se_comprueba_antes_del_borrador_y_del_envio(ResultadoAntivirus motivo, string codigo)
    {
        var conexion = new ConexionIntegracion("cae@cliente.com", "Buzón CAE").Verificada();
        var (handler, conversaciones, graph) = CrearHandler(conexion, almacen: new RechazoAntivirus(motivo));
        var resultado = await handler.Handle(new EnviarMensajeNuevoCommand(
            conexion.Id, ["contacto@cliente.com"], "Bienvenida", "<p>Hola</p>",
            Adjuntos: [new AdjuntoParaEnviarDto("prueba.pdf", "application/pdf", [1])]), CancellationToken.None);

        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Codigo.Should().Be(codigo);
        graph.BorradoresCreados.Should().Be(0);
        graph.VecesEnviado.Should().Be(0);
        conversaciones.Conversaciones.Should().BeEmpty();
    }

    /// <summary>El correo ya salió: un error invitaría a repetirlo. Queda la traza con la que encontrarlo y nada que enlazar.</summary>
    private void SalioSinConstar(Result<Guid> resultado, string mensajeExternoId, string motivo)
    {
        resultado.EsExitoso.Should().BeTrue();
        resultado.Valor.Should().Be(EnviarMensajeNuevoCommand.SinConversacion);
        _trazas.Entradas.Select(e => e.Contenido).Should().Contain(t =>
            t.Contains(mensajeExternoId) && t.Contains(motivo) && t.Contains("Requiere reconciliación manual"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task El_adjunto_enviado_se_apunta_y_no_poder_apuntarlo_no_impide_registrar_el_mensaje(bool falla)
    {
        var conexion = new ConexionIntegracion("cae@cliente.com", "Buzón CAE").Verificada();
        var apuntes = new RegistroArchivosPendientesFalso { Fallo = falla ? new IOException() : null };
        var (handler, conversaciones, _) = CrearHandler(conexion, apuntes: apuntes);

        var resultado = await handler.Handle(new EnviarMensajeNuevoCommand(
            conexion.Id, ["contacto@cliente.com"], "Bienvenida", "<p>Hola</p>",
            Adjuntos: [new AdjuntoParaEnviarDto("formato.pdf", "application/pdf", "%PDF-1.7\n%%EOF"u8.ToArray())]), CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue("el correo ya salió");
        var mensaje = conversaciones.Conversaciones.Single().Mensajes.Single();
        apuntes.Apuntadas.Select(a => a.Clave).Should().Equal(mensaje.Adjuntos.Select(a => a.ArchivoUrl));
        mensaje.Adjuntos.Should().HaveCount(falla ? 0 : 1);
    }

    [Fact]
    public async Task Crea_una_conversacion_nueva_con_el_mensaje_saliente()
    {
        var conexion = new ConexionIntegracion("cae@cliente.com", "Buzón CAE").Verificada();
        var (handler, conversaciones, _) = CrearHandler(conexion);

        var resultado = await handler.Handle(
            new EnviarMensajeNuevoCommand(conexion.Id, ["contacto@cliente.com"], "Bienvenida", "<p>Hola</p>"), CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue();
        var conversacion = conversaciones.Conversaciones.Should().ContainSingle().Which;
        conversacion.Id.Should().Be(resultado.Valor);
        conversacion.Asunto.Should().Be("Bienvenida");
        conversacion.ConexionIntegracionId.Should().Be(conexion.Id);
        conversacion.HiloExternoId.Should().Be("hilo-ext-falso-456");
        var mensaje = conversacion.Mensajes.Should().ContainSingle(m => m.Direccion == DireccionMensaje.Saliente && m.CuerpoHtml == "<p>Hola</p>").Which;
        mensaje.MensajeExternoId.Should().Be("msg-ext-falso-123");
        conversacion.Participantes.Should().ContainSingle(p => p.Email == "contacto@cliente.com" && p.Rol == RolParticipante.Para);
    }

    /// <summary>
    /// El alcance real se memoriza durante la petición: revocar la Asignación de Cartera con el envío ya empezado solo se ve si
    /// la puerta descarta lo memorizado. La revocación cae al registrar la salida, lo último antes de la puerta, y el
    /// invalidador del bloqueo de sugerencias es inerte para que solo pueda descartarlo ella.
    /// </summary>
    [Fact]
    public async Task Si_se_revoca_la_cartera_con_el_alcance_ya_memorizado_no_sale()
    {
        var clienteId = Guid.NewGuid();
        var conexion = new ConexionIntegracion("cae@operador.test", "Buzón CAE", clienteId).Verificada();
        var alcance = new AlcanceMemoizadoConRegistro(
            new AlcanceDatosServiceFalso(tieneAccesoTotal: false, clienteIdsVisibles: [clienteId]));
        var visiblesAlRegistrar = new List<Guid>();
        var registro = new RegistroExportacionFalso
        {
            AlRegistrar = () =>
            {
                alcance.Actual = new AlcanceDatosServiceFalso(tieneAccesoTotal: false, clienteIdsVisibles: []);
                visiblesAlRegistrar.AddRange(alcance.ObtenerClienteIdsVisiblesAsync().GetAwaiter().GetResult()!);
            }
        };
        var (handler, conversaciones, graphClient) = CrearHandler(
            conexion, alcance: alcance, memorias: MemoriasDePrueba.Crear(alcance), registroSalida: registro);

        var resultado = await handler.Handle(
            new EnviarMensajeNuevoCommand(conexion.Id, ["contacto@cliente.com"], "Bienvenida", "<p>Hola</p>"), CancellationToken.None);

        visiblesAlRegistrar.Should().Equal([clienteId], "control del instrumento: ya revocada, el alcance sigue respondiendo lo memorizado");
        resultado.Error.Codigo.Should().Be("ConexionIntegracion.NoEncontrada");
        graphClient.VecesEnviado.Should().Be(0);
        conversaciones.Conversaciones.Should().BeEmpty();
    }

    /// <summary>
    /// El proveedor agrupa el mensaje en un hilo que el circuito tenía cargado con el titular de antes: el titular se compara
    /// con lo guardado, y el mensaje no se suma a la conversación de otro Cliente empresarial.
    /// </summary>
    [Fact]
    public async Task El_titular_del_hilo_existente_se_compara_con_lo_guardado_y_no_con_lo_cargado()
    {
        var clienteId = Guid.NewGuid();
        var conexion = new ConexionIntegracion("cae@operador.test", "Buzón CAE", clienteId).Verificada();
        var (handler, conversaciones, _) = CrearHandler(conexion);
        var cargada = new Conversacion("Bienvenida", clienteId: clienteId);
        cargada.AsociarConexion(conexion.Id, "hilo-ext-falso-456");
        var guardada = new Conversacion("Bienvenida", clienteId: Guid.NewGuid());
        guardada.AsociarConexion(conexion.Id, "hilo-ext-falso-456");
        conversaciones.DejarDesfasada(cargada, guardada);

        var resultado = await handler.Handle(
            new EnviarMensajeNuevoCommand(conexion.Id, ["contacto@cliente.com"], "Bienvenida", "<p>Hola</p>"), CancellationToken.None);

        SalioSinConstar(resultado, "msg-ext-falso-123", "otro titular");
        guardada.Mensajes.Should().BeEmpty();
        cargada.Mensajes.Should().BeEmpty();
    }

    /// <summary>
    /// Otra persona cierra el hilo entre buscarlo y releerlo, con el correo ya enviado: el mensaje va a la continuación o, si aún
    /// no hay, a una conversación nueva enlazada; nunca al historial cerrado.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Si_cierran_el_hilo_mientras_se_relee_el_mensaje_no_se_escribe_en_el_cerrado(bool conContinuacion)
    {
        var conexion = new ConexionIntegracion("cae@operador.test", "Buzón CAE").Verificada();
        var (handler, conversaciones, _) = CrearHandler(conexion);
        var cerrada = new Conversacion("Bienvenida");
        cerrada.AsociarConexion(conexion.Id, "hilo-ext-falso-456");
        conversaciones.Agregar(cerrada);
        Conversacion? continuacion = null;
        conversaciones.AlReleer = _ =>
        {
            if (cerrada.Estado == EstadoConversacion.Cerrada)
                return;
            cerrada.CambiarEstado(EstadoConversacion.Cerrada);
            if (conContinuacion)
                conversaciones.Agregar(continuacion = Conversacion.ContinuarCorreo(cerrada, "Bienvenida"));
        };

        var resultado = await handler.Handle(
            new EnviarMensajeNuevoCommand(conexion.Id, ["contacto@cliente.com"], "Bienvenida", "<p>Hola</p>"), CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue();
        cerrada.Mensajes.Should().BeEmpty();
        var destino = conversaciones.Conversaciones.Should().ContainSingle(c => c.Id != cerrada.Id).Subject;
        resultado.Valor.Should().Be(destino.Id);
        destino.Mensajes.Should().ContainSingle();
        destino.ConversacionAnteriorId.Should().Be(cerrada.Id);
        if (conContinuacion)
            destino.Should().BeSameAs(continuacion);
    }

    /// <summary>El caso inverso: reabren el hilo cerrado entre buscarlo y releerlo, y el mensaje se suma a él.</summary>
    [Fact]
    public async Task Si_reabren_el_hilo_cerrado_mientras_se_relee_el_mensaje_se_suma_a_el()
    {
        var conexion = new ConexionIntegracion("cae@operador.test", "Buzón CAE").Verificada();
        var (handler, conversaciones, _) = CrearHandler(conexion);
        var reabierta = new Conversacion("Bienvenida");
        reabierta.AsociarConexion(conexion.Id, "hilo-ext-falso-456");
        reabierta.CambiarEstado(EstadoConversacion.Cerrada);
        conversaciones.Agregar(reabierta);
        conversaciones.AlReleer = _ => reabierta.CambiarEstado(EstadoConversacion.Abierta);

        var resultado = await handler.Handle(
            new EnviarMensajeNuevoCommand(conexion.Id, ["contacto@cliente.com"], "Bienvenida", "<p>Hola</p>"), CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue();
        conversaciones.Conversaciones.Should().ContainSingle();
        reabierta.Mensajes.Should().ContainSingle();
    }

    /// <summary>El Cliente empresarial del buzón decide quién escribe por él: vale el guardado, no el que el circuito tenía.</summary>
    [Fact]
    public async Task El_buzon_se_autoriza_con_lo_guardado_y_no_con_la_instancia_cargada()
    {
        var clientePropio = Guid.NewGuid();
        var conexion = new ConexionIntegracion("cae@operador.test", "Buzón CAE", clientePropio).Verificada();
        ConexionIntegracionRepositorioFalso repositorio = null!;
        var (handler, _, graphClient) = CrearHandler(conexion, configurarRepositorio: r => repositorio = r,
            alcance: new AlcanceDatosServiceFalso(tieneAccesoTotal: false, clienteIdsVisibles: [clientePropio]));
        repositorio.SimularRastreo = true;
        await repositorio.ObtenerPorIdAsync(conexion.Id);
        repositorio.CambiarDuenoEnBase(conexion.Id, Guid.NewGuid());

        var resultado = await handler.Handle(
            new EnviarMensajeNuevoCommand(conexion.Id, ["contacto@cliente.com"], "Bienvenida", "<p>Hola</p>"), CancellationToken.None);

        resultado.Error.Codigo.Should().Be("ConexionIntegracion.NoEncontrada");
        graphClient.VecesEnviado.Should().Be(0);
        repositorio.VecesLeidaAncla.Should().Be(0, "se rechaza al empezar, no en la última puerta");
    }

    /// <summary>
    /// La Asignación de Cartera de quien escribe se retira con el mensaje a punto de salir: antes de llamar a Graph
    /// (lectura 1) o entre crear el borrador y enviarlo (lectura 2). El buzón es general, así que solo lo ve la cartera.
    /// </summary>
    [Theory]
    [InlineData(true, 1, 0, "Cliente.NoEncontrado")]
    [InlineData(true, 2, 1, "Cliente.NoEncontrado")]
    [InlineData(false, 1, 0, "Empresa.NoEncontrada")]
    [InlineData(false, 2, 1, "Empresa.NoEncontrada")]
    public async Task Si_se_retira_la_cartera_del_destino_antes_de_enviar_no_sale(bool aCliente, int lectura, int borradores, string codigo)
    {
        var destino = Guid.NewGuid();
        List<Guid> cartera = [destino];
        var conexion = new ConexionIntegracion("cae@operador.test", "Buzón CAE").Verificada();
        var (handler, conversaciones, graphClient) = CrearHandler(
            conexion, configurarRepositorio: r => r.AlLeerAncla = n => { if (n == lectura) cartera.Clear(); },
            alcance: new AlcanceDatosServiceFalso(
                tieneAccesoTotal: false, clienteIdsVisibles: aCliente ? cartera : [], empresaIdsVisibles: aCliente ? [] : cartera));

        var resultado = await handler.Handle(
            new EnviarMensajeNuevoCommand(conexion.Id, ["contacto@cliente.com"], "Bienvenida", "<p>Hola</p>",
                ClienteId: aCliente ? destino : null, EmpresaId: aCliente ? null : destino), CancellationToken.None);

        resultado.Error.Codigo.Should().Be(codigo);
        graphClient.VecesEnviado.Should().Be(0);
        graphClient.BorradoresNoEnviados.Should().Be(borradores);
        conversaciones.Conversaciones.Should().BeEmpty();
    }

    /// <summary>Con acceso a todo, el hilo se habría anclado al Cliente empresarial que el buzón tenía al empezar.</summary>
    [Fact]
    public async Task Si_el_buzon_cambia_de_Cliente_empresarial_antes_de_enviar_no_sale()
    {
        var conexion = new ConexionIntegracion("cae@operador.test", "Buzón CAE", Guid.NewGuid()).Verificada();
        var (handler, conversaciones, graphClient) = CrearHandler(
            conexion, configurarRepositorio: r => r.AlLeerAncla = _ => r.CambiarDuenoEnBase(conexion.Id, Guid.NewGuid()));

        var resultado = await handler.Handle(
            new EnviarMensajeNuevoCommand(conexion.Id, ["contacto@cliente.com"], "Bienvenida", "<p>Hola</p>"), CancellationToken.None);

        resultado.Error.Codigo.Should().Be("Conversacion.BuzonCambioAntesDeEnviar");
        graphClient.VecesEnviado.Should().Be(0);
        conversaciones.Conversaciones.Should().BeEmpty();
    }

    [Fact]
    public async Task Si_el_Tenant_pasa_a_ser_solo_Inbound_antes_de_enviar_no_sale_sin_Empresa_contratista()
    {
        var conexion = new ConexionIntegracion("cae@operador.test", "Buzón CAE").Verificada();
        var (handler, _, graphClient) = CrearHandler(conexion, memorias: MemoriasDePrueba.Crear(cierraPorSoloInbound: () => true));

        var resultado = await handler.Handle(
            new EnviarMensajeNuevoCommand(conexion.Id, ["contacto@cliente.com"], "Bienvenida", "<p>Hola</p>"), CancellationToken.None);

        resultado.Error.Codigo.Should().Be("Conversacion.SinEmpresaContratista");
        graphClient.VecesEnviado.Should().Be(0);
    }

    /// <summary>
    /// También cubre a quien elige el buzón por su cuenta (RegistroEnvioReclamacionService, PedirPrioridadValidacion):
    /// todos envían por aquí, y un buzón sin verificar falla con un error claro en vez de cambiar de canal en silencio.
    /// </summary>
    [Fact]
    public async Task Con_la_identidad_del_buzon_sin_verificar_no_envia_y_lo_dice()
    {
        var conexion = new ConexionIntegracion("cae@cliente.com", "Buzón CAE");
        conexion.FijarIdentidadBuzon("inbox-cae");
        var (handler, conversaciones, _) = CrearHandler(conexion);

        var resultado = await handler.Handle(
            new EnviarMensajeNuevoCommand(conexion.Id, ["contacto@cliente.com"], "Bienvenida", "<p>Hola</p>"), CancellationToken.None);

        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Codigo.Should().Be(CaeManager.Application.Integraciones.ErroresBuzonSinVerificar.Codigo);
        conversaciones.Conversaciones.Should().BeEmpty();
    }

    /// <summary>
    /// Puerta justo antes de enviar: la instancia cargada dice operativa, pero otro proceso la pasó a ConError entre la
    /// carga y el envío. Cubre también Reclamación y PedirPrioridad, que envían por aquí.
    /// </summary>
    [Fact]
    public async Task Si_la_conexion_dejo_de_estar_operativa_en_la_base_antes_del_envio_no_envia()
    {
        var conexion = new ConexionIntegracion("cae@operador.test", "Buzón CAE").Verificada();
        var (handler, conversaciones, graphClient) = CrearHandler(conexion, noOperativaEnBase: true);

        var resultado = await handler.Handle(
            new EnviarMensajeNuevoCommand(conexion.Id, ["contacto@tenant.com"], "Bienvenida", "<p>Hola</p>"), CancellationToken.None);

        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Codigo.Should().Be(CaeManager.Application.Integraciones.ErroresBuzonSinVerificar.Codigo);
        graphClient.VecesEnviado.Should().Be(0);
        conversaciones.Conversaciones.Should().BeEmpty();
    }

    /// <summary>
    /// Crear el borrador y enviarlo son dos llamadas a Graph: la conexión pasa la puerta antes de crear el borrador y otro
    /// proceso la pasa a ConError mientras se crea. La segunda relectura, entre crear y enviar, lo ve y el borrador no sale.
    /// </summary>
    [Fact]
    public async Task Si_la_conexion_deja_de_estar_operativa_entre_crear_el_borrador_y_enviarlo_no_lo_envia()
    {
        var conexion = new ConexionIntegracion("cae@operador.test", "Buzón CAE").Verificada();
        var (handler, conversaciones, graphClient) = CrearHandler(conexion, configurarRepositorio: repositorio =>
            repositorio.AlReleer = vez =>
            {
                if (vez == 2)
                    repositorio.NoOperativasEnBase.Add(conexion.Id);
            });

        var resultado = await handler.Handle(
            new EnviarMensajeNuevoCommand(conexion.Id, ["contacto@tenant.com"], "Bienvenida", "<p>Hola</p>"), CancellationToken.None);

        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Codigo.Should().Be(CaeManager.Application.Integraciones.ErroresBuzonSinVerificar.Codigo);
        graphClient.BorradoresCreados.Should().Be(1);
        graphClient.BorradoresNoEnviados.Should().Be(1);
        graphClient.VecesEnviado.Should().Be(0);
        conversaciones.Conversaciones.Should().BeEmpty();
    }

    /// <summary>Un buzón compartido no tiene credencial: el mensaje sale por su dirección y con el token de aplicación de su directorio.</summary>
    [Fact]
    public async Task Con_un_buzon_compartido_envia_por_su_direccion_y_con_el_token_de_aplicacion_del_directorio()
    {
        var directorio = Guid.NewGuid().ToString("D");
        var conexion = ConexionIntegracion.CrearBuzonCompartido("piloto@tenant.com", "Buzón piloto", directorio, Guid.NewGuid()).Verificada();
        var conexionRepositorio = new ConexionIntegracionRepositorioFalso();
        conexionRepositorio.Agregar(conexion);
        var graphClient = new Microsoft365GraphClientFalso();
        var conversaciones = new ConversacionRepositorioFalso();
        var handler = new EnviarMensajeNuevoCommandHandler(
            conexionRepositorio, conversaciones, new ComunicacionesQueryContextFalso(), new AlcanceDatosServiceFalso(), new CaeManager.Application.Common.InvalidadorAlcanceInerte(), MemoriasDePrueba.Crear(), graphClient,
            new AccesoGraphService(new CredencialIntegracionRepositorioFalso(), graphClient),
            new FileStorageServiceFalso(), new FileStorageServiceFalso().ConApunte(), new ResolucionParticipanteConversacionServiceFalso(), new UnitOfWorkFalso(), new RegistroExportacionFalso(),
            new(new RegistroExportacionFalso(), new ActorAuditoriaFijoFalso(), new TenantActualFijoFalso()),
            new ActorAuditoriaFijoFalso(), new TenantActualFijoFalso(), new DescarteCambiosPendientesFalso(conversaciones), new TransaccionDeComandoFalsa());

        var resultado = await handler.Handle(
            new EnviarMensajeNuevoCommand(conexion.Id, ["contacto@tenant.com"], "Bienvenida", "<p>Hola</p>"), CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue();
        graphClient.BuzonesUsados.Should().ContainSingle().Which.Should().Be(new BuzonGraph("piloto@tenant.com", true));
        graphClient.DirectoriosConTokenDeAplicacion.Should().Equal(directorio);
        graphClient.VecesRefrescado.Should().Be(0, "no hay token delegado que refrescar");
        conversaciones.Conversaciones.Should().ContainSingle().Which.Mensajes
            .Should().ContainSingle(m => m.Direccion == DireccionMensaje.Saliente && m.Remitente == "piloto@tenant.com");
    }

    [Fact]
    public async Task La_copia_viaja_al_proveedor_y_queda_como_participante_Cc_del_hilo()
    {
        var conexion = new ConexionIntegracion("cae@cliente.com", "Buzón CAE").Verificada();
        var (handler, conversaciones, graphClient) = CrearHandler(conexion);

        var resultado = await handler.Handle(
            new EnviarMensajeNuevoCommand(
                conexion.Id, ["contacto@cliente.com"], "Reclamación", "<p>Hola</p>", Copia: ["coordinacion@arcosspa.example"]),
            CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue();
        graphClient.UltimaCopia.Should().Equal("coordinacion@arcosspa.example");
        var conversacion = conversaciones.Conversaciones.Should().ContainSingle().Which;
        conversacion.Participantes.Should().ContainSingle(p => p.Email == "contacto@cliente.com" && p.Rol == RolParticipante.Para);
        conversacion.Participantes.Should().ContainSingle(p => p.Email == "coordinacion@arcosspa.example" && p.Rol == RolParticipante.Cc);
    }

    [Fact]
    public async Task Con_conexion_deshabilitada_devuelve_fallo_y_no_crea_nada()
    {
        var conexion = new ConexionIntegracion("cae@cliente.com", "Buzón CAE").Verificada();
        conexion.Deshabilitar();
        var (handler, conversaciones, _) = CrearHandler(conexion);

        var resultado = await handler.Handle(
            new EnviarMensajeNuevoCommand(conexion.Id, ["contacto@cliente.com"], "Bienvenida", "<p>Hola</p>"), CancellationToken.None);

        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Codigo.Should().Be("ConexionIntegracion.NoDisponible");
        conversaciones.Conversaciones.Should().BeEmpty();
    }

    [Fact]
    public async Task Si_el_envio_por_Graph_falla_no_crea_la_conversacion()
    {
        var conexion = new ConexionIntegracion("cae@cliente.com", "Buzón CAE").Verificada();
        var (handler, conversaciones, graphClient) = CrearHandler(conexion);
        graphClient.FallaEnvio = true;

        var resultado = await handler.Handle(
            new EnviarMensajeNuevoCommand(conexion.Id, ["contacto@cliente.com"], "Bienvenida", "<p>Hola</p>"), CancellationToken.None);

        resultado.EsFallido.Should().BeTrue();
        conversaciones.Conversaciones.Should().BeEmpty();
    }

    /// <summary>El refresh token anterior puede haber dejado de valer al renovarlo: no se pierde porque Graph rechace el envío.</summary>
    [Fact]
    public async Task Si_el_envio_por_Graph_falla_la_credencial_renovada_ya_esta_guardada()
    {
        var conexion = new ConexionIntegracion("cae@cliente.com", "Buzón CAE").Verificada();
        var credenciales = new CredencialIntegracionRepositorioFalso();
        var (handler, _, graphClient) = CrearHandler(conexion, credenciales: credenciales);
        graphClient.FallaEnvio = true;

        var resultado = await handler.Handle(
            new EnviarMensajeNuevoCommand(conexion.Id, ["contacto@cliente.com"], "Bienvenida", "<p>Hola</p>"), CancellationToken.None);

        resultado.EsFallido.Should().BeTrue();
        graphClient.VecesEnviado.Should().Be(1, "control del instrumento: el fallo es del envío");
        credenciales.RenovacionesGuardadas.Should().Equal(graphClient.RefreshTokenDevuelto);
    }

    [Fact]
    public async Task Si_no_se_puede_guardar_la_credencial_renovada_no_sale_nada()
    {
        var conexion = new ConexionIntegracion("cae@cliente.com", "Buzón CAE").Verificada();
        var credenciales = new CredencialIntegracionRepositorioFalso
        {
            ExcepcionAlGuardarRenovacion = new InvalidOperationException("Otro circuito la renovó antes.")
        };
        var (handler, conversaciones, graphClient) = CrearHandler(conexion, credenciales: credenciales);

        var enviar = () => handler.Handle(
            new EnviarMensajeNuevoCommand(conexion.Id, ["contacto@cliente.com"], "Bienvenida", "<p>Hola</p>"), CancellationToken.None);

        await enviar.Should().ThrowAsync<InvalidOperationException>();
        graphClient.VecesEnviado.Should().Be(0);
        conversaciones.Conversaciones.Should().BeEmpty();
    }

    [Fact]
    public async Task Guarda_los_adjuntos_en_el_mensaje_creado()
    {
        var conexion = new ConexionIntegracion("cae@cliente.com", "Buzón CAE").Verificada();
        var (handler, conversaciones, _) = CrearHandler(conexion);
        var adjuntos = new[] { new AdjuntoParaEnviarDto("bienvenida.pdf", "application/pdf", [9, 9]) };

        var resultado = await handler.Handle(
            new EnviarMensajeNuevoCommand(conexion.Id, ["contacto@cliente.com"], "Bienvenida", "<p>Hola</p>", Adjuntos: adjuntos),
            CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue();
        conversaciones.Conversaciones.Single().Mensajes.Single().Adjuntos.Should()
            .ContainSingle(a => a.NombreArchivo == "bienvenida.pdf" && a.TamanoBytes == 2);
    }

    [Fact]
    public async Task La_salida_del_buzon_conserva_el_identificador_del_envio_de_reclamacion()
    {
        var (conexion, mensaje, envioId) = await EnvioIdempotenteDeLaReclamacionTests.PrepararSalidaDeReclamacionAsync();
        var registro = new RegistroExportacionFalso();
        var (handler, _, _) = CrearHandler(conexion, registroSalida: registro);
        (await handler.Handle(mensaje, CancellationToken.None)).EsExitoso.Should().BeTrue();
        registro.Filas.Should().ContainSingle().Which.Criterios.Should().Contain("envioReclamacionId", envioId.ToString());
        var salida = registro.Aceptaciones.Should().ContainSingle().Which;
        using var datos = System.Text.Json.JsonDocument.Parse(salida.DatosDespues!);
        datos.RootElement.GetProperty("criterios").GetProperty("envioReclamacionId").GetGuid().Should().Be(envioId);
    }

    [Fact]
    public async Task Un_adjunto_cuyo_nombre_no_se_puede_registrar_no_crea_borrador_ni_conversacion_ni_rastro_de_salida()
    {
        var conexion = new ConexionIntegracion("cae@cliente.com", "Buzón CAE").Verificada();
        var registroSalida = new RegistroExportacionFalso();
        var (handler, conversaciones, graphClient) = CrearHandler(conexion, registroSalida: registroSalida);
        var adjuntos = new[] { new AdjuntoParaEnviarDto(new string('a', 300) + ".pdf", "application/pdf", [9]) };

        var resultado = await handler.Handle(
            new EnviarMensajeNuevoCommand(conexion.Id, ["contacto@cliente.com"], "Bienvenida", "<p>Hola</p>", Adjuntos: adjuntos),
            CancellationToken.None);

        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Codigo.Should().Be("Conversacion.AdjuntoNoRegistrable");
        resultado.Error.Mensaje.Should().Contain("1.º adjunto").And.Contain("Cambia el nombre del archivo por uno más corto");
        graphClient.BorradoresCreados.Should().Be(0);
        graphClient.VecesEnviado.Should().Be(0);
        conversaciones.Conversaciones.Should().BeEmpty();
        registroSalida.Filas.Should().BeEmpty();
    }

    [Fact]
    public async Task Un_adjunto_valido_sale_y_se_guarda_con_su_tipo_de_contenido()
    {
        var conexion = new ConexionIntegracion("cae@cliente.com", "Buzón CAE").Verificada();
        var (handler, conversaciones, graphClient) = CrearHandler(conexion);
        var adjuntos = new[] { new AdjuntoParaEnviarDto("bienvenida.pdf", "application/pdf", [9]) };

        var resultado = await handler.Handle(
            new EnviarMensajeNuevoCommand(conexion.Id, ["contacto@cliente.com"], "Bienvenida", "<p>Hola</p>", Adjuntos: adjuntos),
            CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue();
        graphClient.UltimosAdjuntos.Should().ContainSingle().Which.TipoContenido.Should().Be("application/pdf");
        conversaciones.Conversaciones.Single().Mensajes.Single().Adjuntos.Should()
            .ContainSingle(a => a.TipoContenido == "application/pdf");
    }

    [Fact]
    public async Task Un_adjunto_sin_tipo_de_contenido_sale_y_se_guarda_como_archivo_generico()
    {
        var conexion = new ConexionIntegracion("cae@cliente.com", "Buzón CAE").Verificada();
        var (handler, conversaciones, graphClient) = CrearHandler(conexion);
        var adjuntos = new[] { new AdjuntoParaEnviarDto("plano.dwg", "", [9]) };

        var resultado = await handler.Handle(
            new EnviarMensajeNuevoCommand(conexion.Id, ["contacto@cliente.com"], "Bienvenida", "<p>Hola</p>", Adjuntos: adjuntos),
            CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue();
        graphClient.UltimosAdjuntos.Should().ContainSingle()
            .Which.TipoContenido.Should().Be(AdjuntoMensaje.TipoContenidoPorDefecto);
        conversaciones.Conversaciones.Single().Mensajes.Single().Adjuntos.Should()
            .ContainSingle(a => a.TipoContenido == AdjuntoMensaje.TipoContenidoPorDefecto);
    }

    [Fact]
    public async Task Un_entrante_con_el_mismo_hilo_externo_se_suma_al_hilo_existente_en_vez_de_crear_uno_nuevo()
    {
        var conexion = new ConexionIntegracion("cae@cliente.com", "Buzón CAE").Verificada();
        var conexionRepositorio = new ConexionIntegracionRepositorioFalso();
        conexionRepositorio.Agregar(conexion);
        var credencialRepositorio = new CredencialIntegracionRepositorioFalso();
        credencialRepositorio.Agregar(new CredencialIntegracion(conexion.Id, "refresh-token"));
        var graphClient = new Microsoft365GraphClientFalso
        {
            MensajeEnviadoADevolver = new MensajeEnviadoGraphDto("msg-saliente-1", "hilo-compartido-123")
        };
        var accesoGraph = new AccesoGraphService(credencialRepositorio, graphClient);
        var conversaciones = new ConversacionRepositorioFalso();
        var unitOfWork = new UnitOfWorkFalso();

        var handler = new EnviarMensajeNuevoCommandHandler(
            conexionRepositorio, conversaciones, new ComunicacionesQueryContextFalso(), new AlcanceDatosServiceFalso(), new CaeManager.Application.Common.InvalidadorAlcanceInerte(), MemoriasDePrueba.Crear(), graphClient, accesoGraph,
            new FileStorageServiceFalso(), new FileStorageServiceFalso().ConApunte(), new ResolucionParticipanteConversacionServiceFalso(), unitOfWork, new RegistroExportacionFalso(),
            new(new RegistroExportacionFalso(), new ActorAuditoriaFijoFalso(), new TenantActualFijoFalso()),
            new ActorAuditoriaFijoFalso(), new TenantActualFijoFalso(), new DescarteCambiosPendientesFalso(conversaciones), new TransaccionDeComandoFalsa());

        // 1. Enviar mensaje saliente
        var resultadoEnvio = await handler.Handle(
            new EnviarMensajeNuevoCommand(conexion.Id, ["contacto@cliente.com"], "Consulta CAE", "<p>Mensaje inicial</p>"),
            CancellationToken.None);
        resultadoEnvio.EsExitoso.Should().BeTrue();

        var conversacionOriginal = conversaciones.Conversaciones.Should().ContainSingle().Which;
        conversacionOriginal.ConexionIntegracionId.Should().Be(conexion.Id);
        conversacionOriginal.HiloExternoId.Should().Be("hilo-compartido-123");

        // 2. Simular respuesta entrante del cliente con el mismo HiloExternoId
        graphClient.MensajeIdsADevolver = ["msg-entrante-2"];
        graphClient.MensajeADevolver = new MensajeGraphDto(
            "msg-entrante-2", "hilo-compartido-123", "Re: Consulta CAE", "contacto@cliente.com", "<p>Respuesta cliente</p>",
            DateTime.UtcNow, [new ParticipanteGraphDto("contacto@cliente.com", RolParticipante.De)], []);

        var servicioIngesta = new IngestaWebhookService(
            conexionRepositorio, conversaciones, graphClient, accesoGraph,
            new FileStorageServiceFalso(),
            new SugerenciaVisitaCorreoServiceFalso(),
            new SugerenciaGestionCorreoServiceFalso(),
            new ResolucionParticipanteConversacionServiceFalso(),
            new ResolucionProveedorPlataformaCaeServiceFalso(),
            new ClasificacionRuidoMensajeRepositorioFalso(),
            new ClasificacionRuidoMensajeServiceFalso(),
            new RelevanciaCaeServiceFalso(),
            new AlertaCriticaServiceFalso(),
            NullLogger<IngestaWebhookService>.Instance, new CaeManager.Application.Tests.Comunicaciones.IntencionConversacionServiceFalso(),
            CaeManager.Application.Tests.Integraciones.ResponsableBuzonElegibleDePrueba.Con(null));

        var eventoWebhook = new EventoWebhook(conexion.Id, "{\"value\":[{}]}");
        await servicioIngesta.ProcesarAsync(eventoWebhook, CancellationToken.None);

        // 3. Afirmar que NO se ha creado una conversación nueva y que la respuesta se ha sumado al hilo
        conversaciones.Conversaciones.Should().HaveCount(1);
        conversacionOriginal.Mensajes.Should().HaveCount(2);
        conversacionOriginal.Mensajes.Should().ContainSingle(m => m.Direccion == DireccionMensaje.Saliente && m.MensajeExternoId == "msg-saliente-1");
        conversacionOriginal.Mensajes.Should().ContainSingle(m => m.Direccion == DireccionMensaje.Entrante && m.MensajeExternoId == "msg-entrante-2");
    }

    [Fact]
    public async Task Si_Graph_devuelve_un_HiloExternoId_existente_reutiliza_la_conversacion_en_vez_de_duplicarla()
    {
        var conexion = new ConexionIntegracion("cae@cliente.com", "Buzón CAE").Verificada();
        var (handler, conversaciones, graphClient) = CrearHandler(conexion);
        graphClient.MensajeEnviadoADevolver = new MensajeEnviadoGraphDto("msg-saliente-2", "hilo-existente-456");

        var conversacionPrevia = new Conversacion("Conversación anterior");
        conversacionPrevia.AsociarConexion(conexion.Id, "hilo-existente-456");
        conversaciones.Agregar(conversacionPrevia);

        var resultado = await handler.Handle(
            new EnviarMensajeNuevoCommand(conexion.Id, ["contacto@cliente.com"], "Nuevo envío", "<p>Segunda parte</p>"),
            CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue();
        resultado.Valor.Should().Be(conversacionPrevia.Id);
        conversaciones.Conversaciones.Should().ContainSingle();
        conversacionPrevia.Mensajes.Should().ContainSingle(m => m.MensajeExternoId == "msg-saliente-2");
    }

    [Fact]
    public async Task Ancla_el_hilo_nuevo_a_la_Empresa_cuando_se_pide_asi()
    {
        var conexion = new ConexionIntegracion("cae@cliente.com", "Buzón CAE").Verificada();
        var (handler, conversaciones, _) = CrearHandler(conexion);
        var empresaId = Guid.NewGuid();

        var resultado = await handler.Handle(
            new EnviarMensajeNuevoCommand(
                conexion.Id, ["agenda@contratista.com"], "Documentación pendiente", "<p>…</p>", EmpresaId: empresaId),
            CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue();
        var conversacion = conversaciones.Conversaciones.Should().ContainSingle().Subject;
        conversacion.EmpresaId.Should().Be(empresaId);
        conversacion.ClienteId.Should().BeNull(
            "sin ancla el hilo caería en la cola de triage, que ve toda la gestión CAE");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task No_escribe_en_un_hilo_existente_que_pertenece_a_otro_titular(bool ancladoACliente)
    {
        // Outlook agrupa por asunto y destinatario, así que Graph puede
        // devolver el HiloExternoId de una conversación que ya tiene dueño.
        // Sumarle el mensaje lo metería en la bandeja de quien tenga ESE
        // titular en cartera y lo escondería de quien tiene el nuestro: el
        // alcance comprobado al entrar se perdería en el último paso.
        var conexion = new ConexionIntegracion("cae@cliente.com", "Buzón CAE").Verificada();
        var (handler, conversaciones, graphClient) = CrearHandler(conexion);
        graphClient.MensajeEnviadoADevolver = new MensajeEnviadoGraphDto("msg-3", "hilo-ajeno-789");

        var otroTitular = Guid.NewGuid();
        var ajena = ancladoACliente
            ? new Conversacion("Hilo de otro cliente", clienteId: otroTitular)
            : new Conversacion("Hilo de otra empresa", clienteId: null, empresaId: otroTitular);
        ajena.AsociarConexion(conexion.Id, "hilo-ajeno-789");
        conversaciones.Agregar(ajena);

        var mando = ancladoACliente
            ? new EnviarMensajeNuevoCommand(conexion.Id, ["c@x.com"], "Asunto", "<p>…</p>", ClienteId: Guid.NewGuid())
            : new EnviarMensajeNuevoCommand(conexion.Id, ["c@x.com"], "Asunto", "<p>…</p>", EmpresaId: Guid.NewGuid());

        var resultado = await handler.Handle(mando, CancellationToken.None);

        SalioSinConstar(resultado, "msg-3", "otro titular");
        conversaciones.Conversaciones.Should().ContainSingle("no se crea otro hilo");
        ajena.Mensajes.Should().BeEmpty("el mensaje no puede acabar en el hilo de otro titular");
    }

    [Fact]
    public async Task No_envia_desde_el_buzon_personal_de_otro_gestor_aunque_se_le_pase_su_Id()
    {
        // Regresión: sin este check, cualquiera con acceso a Comunicaciones
        // podía enviar correo desde el buzón personal de un colega pasando su
        // ConexionIntegracionId a mano — el Cliente-cartera no protege un
        // buzón personal, porque tiene ClienteId null.
        var conexionPersonal = new ConexionIntegracion(
            "gestor.otro@ejemplo.local", "Buzón personal", gestorPropietarioId: Guid.NewGuid()).Verificada();
        var conexionRepositorio = new ConexionIntegracionRepositorioFalso();
        conexionRepositorio.Agregar(conexionPersonal);
        var credencialRepositorio = new CredencialIntegracionRepositorioFalso();
        credencialRepositorio.Agregar(new CredencialIntegracion(conexionPersonal.Id, "refresh-token"));
        var graphClient = new Microsoft365GraphClientFalso();
        var accesoGraph = new AccesoGraphService(credencialRepositorio, graphClient);
        var conversaciones = new ConversacionRepositorioFalso();

        var handler = new EnviarMensajeNuevoCommandHandler(
            conexionRepositorio, conversaciones, new ComunicacionesQueryContextFalso(), new AlcanceDatosServiceFalso(conexionIntegracionVisible: false), new CaeManager.Application.Common.InvalidadorAlcanceInerte(), MemoriasDePrueba.Crear(), graphClient, accesoGraph,
            new FileStorageServiceFalso(), new FileStorageServiceFalso().ConApunte(), new ResolucionParticipanteConversacionServiceFalso(), new UnitOfWorkFalso(), new RegistroExportacionFalso(),
            new(new RegistroExportacionFalso(), new ActorAuditoriaFijoFalso(), new TenantActualFijoFalso()),
            new ActorAuditoriaFijoFalso(), new TenantActualFijoFalso(), new DescarteCambiosPendientesFalso(conversaciones), new TransaccionDeComandoFalsa());

        var resultado = await handler.Handle(
            new EnviarMensajeNuevoCommand(conexionPersonal.Id, ["destinatario@cliente.com"], "Asunto", "<p>Cuerpo</p>"),
            CancellationToken.None);

        resultado.EsFallido.Should().BeTrue();
        conversaciones.Conversaciones.Should().BeEmpty();
    }

    /// <summary>
    /// D6=a: al Tenant solo Inbound con el papel de Tenant de origen (marco <see cref="AmbitoComunicacionesSoloInbound"/>,
    /// que fija la guarda) solo le quedan los hilos anclados a una Empresa contratista. «Redactar» sin Empresa abriría un
    /// hilo sin ancla (triaje) que ese Tenant no ve: se rechaza antes de enviar.
    /// </summary>
    [Fact]
    public async Task Con_el_marco_solo_Inbound_sin_Empresa_se_rechaza_sin_enviar_ni_crear_el_hilo()
    {
        var conexion = new ConexionIntegracion("cae@cliente.com", "Buzón CAE").Verificada();
        var (handler, conversaciones, graphClient) = CrearHandler(conexion);

        Result<Guid> resultado;
        using (AmbitoComunicacionesSoloInbound.Fijar(acotada: true))
            resultado = await handler.Handle(
                new EnviarMensajeNuevoCommand(conexion.Id, ["contacto@cliente.com"], "Bienvenida", "<p>Hola</p>"), CancellationToken.None);

        resultado.Error.Should().Be(ErroresEnviarMensajeNuevo.SinEmpresaContratista);
        graphClient.VecesEnviado.Should().Be(0, "no sale ningún correo");
        conversaciones.Conversaciones.Should().BeEmpty();
    }

    /// <summary>
    /// D6=a: si el proveedor agrupa el envío en un hilo existente sin ancla (triaje) o anclado a un Cliente, el Tenant solo
    /// Inbound escribiría en un hilo que no ve. El correo ya salió, pero no se suma a ese hilo.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Con_el_marco_solo_Inbound_no_escribe_en_un_hilo_existente_sin_Empresa(bool ancladoACliente)
    {
        var conexion = new ConexionIntegracion("cae@cliente.com", "Buzón CAE").Verificada();
        var (handler, conversaciones, graphClient) = CrearHandler(conexion);
        graphClient.MensajeEnviadoADevolver = new MensajeEnviadoGraphDto("msg-4", "hilo-triaje-321");
        var existente = ancladoACliente
            ? new Conversacion("Hilo de un Cliente", clienteId: Guid.NewGuid())
            : new Conversacion("Hilo de triaje");
        existente.AsociarConexion(conexion.Id, "hilo-triaje-321");
        conversaciones.Agregar(existente);

        Result<Guid> resultado;
        using (AmbitoComunicacionesSoloInbound.Fijar(acotada: true))
            resultado = await handler.Handle(
                new EnviarMensajeNuevoCommand(conexion.Id, ["c@contratista.com"], "Asunto", "<p>…</p>", EmpresaId: Guid.NewGuid()),
                CancellationToken.None);

        SalioSinConstar(resultado, "msg-4", "sin Empresa contratista");
        existente.Mensajes.Should().BeEmpty("el mensaje no puede acabar en un hilo que ese Tenant no ve");
        conversaciones.Conversaciones.Should().ContainSingle("no se crea otro hilo");
    }

    /// <summary>
    /// D6=a, hilo anterior cerrado sin Empresa (triaje o de un Cliente): el mensaje no se escribe en él ni se enlaza a él;
    /// abre un hilo nuevo anclado a la Empresa y no se pierde.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Con_el_marco_solo_Inbound_un_hilo_anterior_cerrado_sin_Empresa_no_se_enlaza_y_se_abre_uno_de_la_Empresa(bool ancladoACliente)
    {
        var conexion = new ConexionIntegracion("cae@cliente.com", "Buzón CAE").Verificada();
        var (handler, conversaciones, graphClient) = CrearHandler(conexion);
        graphClient.MensajeEnviadoADevolver = new MensajeEnviadoGraphDto("msg-6", "hilo-cerrado-987");
        var anterior = ancladoACliente
            ? new Conversacion("Hilo cerrado de un Cliente", clienteId: Guid.NewGuid())
            : new Conversacion("Hilo cerrado de triaje");
        anterior.AsociarConexion(conexion.Id, "hilo-cerrado-987");
        anterior.CambiarEstado(EstadoConversacion.Cerrada);
        conversaciones.Agregar(anterior);
        var empresaId = Guid.NewGuid();

        Result<Guid> resultado;
        using (AmbitoComunicacionesSoloInbound.Fijar(acotada: true))
            resultado = await handler.Handle(
                new EnviarMensajeNuevoCommand(conexion.Id, ["c@contratista.com"], "Asunto", "<p>…</p>", EmpresaId: empresaId),
                CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue(resultado.EsFallido ? resultado.Error.Codigo : string.Empty);
        anterior.Mensajes.Should().BeEmpty();
        var nueva = conversaciones.Conversaciones.Should().ContainSingle(c => c.Id == resultado.Valor).Subject;
        nueva.Should().NotBeSameAs(anterior);
        nueva.EmpresaId.Should().Be(empresaId);
        nueva.ConversacionAnteriorId.Should().BeNull("no se enlaza a un hilo que ese Tenant no ve");
    }

    /// <summary>Control de las de arriba: con una Empresa, el marco deja enviar, abrir el hilo y sumarse al de esa Empresa.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Con_el_marco_solo_Inbound_y_una_Empresa_envia_y_ancla_el_hilo_a_ella(bool hiloExistenteDeLaEmpresa)
    {
        var conexion = new ConexionIntegracion("cae@cliente.com", "Buzón CAE").Verificada();
        var (handler, conversaciones, graphClient) = CrearHandler(conexion);
        var empresaId = Guid.NewGuid();
        Conversacion? existente = null;
        if (hiloExistenteDeLaEmpresa)
        {
            graphClient.MensajeEnviadoADevolver = new MensajeEnviadoGraphDto("msg-5", "hilo-empresa-654");
            existente = new Conversacion("Hilo de la Empresa", clienteId: null, empresaId: empresaId);
            existente.AsociarConexion(conexion.Id, "hilo-empresa-654");
            conversaciones.Agregar(existente);
        }

        Result<Guid> resultado;
        using (AmbitoComunicacionesSoloInbound.Fijar(acotada: true))
            resultado = await handler.Handle(
                new EnviarMensajeNuevoCommand(conexion.Id, ["agenda@contratista.com"], "Documentación", "<p>…</p>", EmpresaId: empresaId),
                CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue(resultado.EsFallido ? resultado.Error.Codigo : string.Empty);
        graphClient.VecesEnviado.Should().Be(1);
        var conversacion = conversaciones.Conversaciones.Should().ContainSingle().Subject;
        conversacion.Id.Should().Be(resultado.Valor);
        conversacion.EmpresaId.Should().Be(empresaId);
        conversacion.ClienteId.Should().BeNull();
        conversacion.Mensajes.Should().ContainSingle(m => m.Direccion == DireccionMensaje.Saliente);
        if (existente is not null)
            conversacion.Should().BeSameAs(existente);
    }
}
