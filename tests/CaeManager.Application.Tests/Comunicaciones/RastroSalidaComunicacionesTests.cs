using CaeManager.Application.Common;
using CaeManager.Application.Comunicaciones;
using CaeManager.Application.Comunicaciones.Commands.EnviarMensajeNuevo;
using CaeManager.Application.Comunicaciones.Commands.ResponderConversacion;
using CaeManager.Application.Comunicaciones.Commands.ResponderConversacionWhatsApp;
using CaeManager.Application.Comunicaciones.Eventos;
using CaeManager.Application.Dashboard;
using CaeManager.Application.Integraciones;
using CaeManager.Application.Reclamaciones.Eventos;
using CaeManager.Application.Tests.Clientes;
using CaeManager.Application.Tests.Common;
using CaeManager.Application.Tests.Dashboard;
using CaeManager.Application.Tests.Integraciones;
using CaeManager.Domain.Auditoria;
using CaeManager.Domain.Comunicaciones;
using CaeManager.Domain.Integraciones;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace CaeManager.Application.Tests.Comunicaciones;

/// <summary>C-11, decisión D-5 (a): cada correo que sale deja una fila, con el destinatario enmascarado y antes de salir.</summary>
public class RastroSalidaComunicacionesTests
{
    private readonly ConexionIntegracion _conexion = new ConexionIntegracion("cae@cliente.com", "Buzón CAE").Verificada();
    private readonly Microsoft365GraphClientFalso _graph = new();
    private readonly ConversacionRepositorioFalso _conversaciones = new();
    private readonly DescarteCambiosPendientesFalso _descarte;
    private readonly WhatsAppCloudApiClientFalso _whatsApp = new();

    public RastroSalidaComunicacionesTests() => _descarte = new(_conversaciones);

    private (ConexionIntegracionRepositorioFalso Conexiones, AccesoGraphService Acceso) Dependencias()
    {
        var conexiones = new ConexionIntegracionRepositorioFalso();
        conexiones.Agregar(_conexion);
        var credenciales = new CredencialIntegracionRepositorioFalso();
        credenciales.Agregar(new CredencialIntegracion(_conexion.Id, "refresh-token"));
        return (conexiones, new AccesoGraphService(credenciales, _graph));
    }

    private EnviarMensajeNuevoCommandHandler HandlerNuevo(
        RegistroExportacionFalso registro, IActorAuditoria? actor = null, ITenantActual? tenant = null)
    {
        var (conexiones, acceso) = Dependencias();
        actor ??= new ActorAuditoriaFijoFalso();
        tenant ??= new TenantActualFijoFalso();
        return new EnviarMensajeNuevoCommandHandler(
            conexiones, _conversaciones, new ComunicacionesQueryContextFalso(), new AlcanceDatosServiceFalso(), new CaeManager.Application.Common.InvalidadorAlcanceInerte(), MemoriasDePrueba.Crear(), _graph, acceso,
            new FileStorageServiceFalso(), new FileStorageServiceFalso().ConApunte(), new ResolucionParticipanteConversacionServiceFalso(), new UnitOfWorkFalso(), registro,
            new(registro, actor, tenant),
            actor, tenant, new DescarteCambiosPendientesFalso(_conversaciones), new TransaccionDeComandoFalsa());
    }

    private ResponderConversacionCommandHandler HandlerRespuesta(
        RegistroExportacionFalso registro, bool remitenteSimulado = false, IUnitOfWork? unitOfWork = null)
    {
        var (conexiones, acceso) = Dependencias();
        return new ResponderConversacionCommandHandler(
            _conversaciones, new ComunicacionesQueryContextFalso(), conexiones, new AlcanceDatosServiceFalso(), _graph, acceso, new FileStorageServiceFalso(), new FileStorageServiceFalso().ConApunte(),
            Options.Create(new ComunicacionesRemitenteOptions { PermitirRemitenteSimulado = remitenteSimulado }),
            unitOfWork ?? new UnitOfWorkFalso(), NullLogger<ResponderConversacionCommandHandler>.Instance, registro, _descarte, MemoriasDePrueba.Crear(), new ActorAuditoriaFijoFalso(), new TenantActualFijoFalso(), new CaeManager.Application.Tests.Clientes.TransaccionDeComandoFalsa());
    }

    private Conversacion ConversacionConEntrante(bool conBuzon = true)
    {
        var conversacion = new Conversacion("Vigencias", clienteId: Guid.NewGuid());
        if (conBuzon)
            conversacion.AsociarConexion(_conexion.Id, "hilo-1");
        conversacion.AgregarMensaje(
            DireccionMensaje.Entrante, CanalConversacion.Correo, "contraparte@ejemplo.com", "<p>hola</p>", mensajeExternoId: "graph-msg-1");
        _conversaciones.Agregar(conversacion);
        return conversacion;
    }

    private EnviarMensajeNuevoCommand Comando(OrigenSalidaComunicacion origen = OrigenSalidaComunicacion.Redaccion) => new(
        _conexion.Id, ["contacto@cliente.com", "otra@tercero.es"], "Asunto con datos", "<p>Cuerpo con datos</p>",
        Adjuntos: [new AdjuntoParaEnviarDto("Juan Perez 12345678Z.pdf", "application/pdf", new byte[10])],
        Copia: ["copia@cliente.com"], Origen: origen);

    [Fact]
    public async Task Un_mensaje_nuevo_deja_una_sola_fila_con_destinatarios_enmascarados()
    {
        var registro = new RegistroExportacionFalso();

        await HandlerNuevo(registro).Handle(Comando(OrigenSalidaComunicacion.Informe), CancellationToken.None);

        var fila = registro.Filas.Should().ContainSingle().Subject;
        fila.EntidadTipo.Should().Be(nameof(Mensaje));
        fila.Filas.Should().Be(1, "cuentan los adjuntos, no los destinatarios");
        fila.Criterios["origen"].Should().Be("Informe");
        fila.Criterios["conexionId"].Should().Be(_conexion.Id.ToString());
        fila.Criterios["destinatarios"].Should().Be("c***@cliente.com, o***@tercero.es");
        fila.Criterios["copia"].Should().Be("c***@cliente.com");
        fila.Criterios["adjuntosBytes"].Should().Be("10");
        fila.Criterios.Should().NotContainKey("centroId");
    }

    [Fact]
    public async Task La_prioridad_identifica_el_Centro_antes_de_enviar()
    {
        var centro = Guid.NewGuid();
        var registro = new RegistroExportacionFalso { AlRegistrar = () => _graph.VecesEnviado.Should().Be(0) };
        var mensaje = Comando(OrigenSalidaComunicacion.PrioridadValidacion) with { CentroPrioridadId = centro };

        await HandlerNuevo(registro).Handle(mensaje, CancellationToken.None);

        var criterios = registro.Filas.Should().ContainSingle().Which.Criterios;
        criterios.Should().Contain("centroId", centro.ToString());
        criterios.Should().NotContainKey("envioReclamacionId");
        criterios.Should().Contain("intento", "true");
        var salida = registro.Aceptaciones.Should().ContainSingle().Which;
        salida.Accion.Should().Be(RegistroAuditoria.AccionSalidaAceptada);
        var acto = ActividadDeCentros.Extraer(new ActoAuditado(salida.EntidadTipo, salida.EntidadId,
            salida.FechaUtc, true, salida.DatosDespues));
        acto.Tipo.Should().Be("SalidaPrioridad");
        acto.Id.Should().Be(centro);
        _graph.VecesEnviado.Should().Be(1);
    }

    [Theory]
    [InlineData(OrigenSalidaComunicacion.PrioridadValidacion)]
    [InlineData(OrigenSalidaComunicacion.Reclamacion)]
    public async Task Graph_rechaza_el_envio_y_el_intento_no_cuenta_como_salida(OrigenSalidaComunicacion origen)
    {
        _graph.FallaEnvio = true;
        var registro = new RegistroExportacionFalso();
        var mensaje = Comando(origen) with
        {
            CentroPrioridadId = origen == OrigenSalidaComunicacion.PrioridadValidacion ? Guid.NewGuid() : null,
            EnvioReclamacionId = origen == OrigenSalidaComunicacion.Reclamacion ? Guid.NewGuid() : null,
        };

        var resultado = await HandlerNuevo(registro).Handle(mensaje, CancellationToken.None);

        resultado.EsFallido.Should().BeTrue();
        registro.Aceptaciones.Should().BeEmpty();
        var fila = registro.Filas.Should().ContainSingle().Which;
        var datos = System.Text.Json.JsonSerializer.Serialize(new { criterios = fila.Criterios });
        ActividadDeCentros.Extraer(new ActoAuditado(fila.EntidadTipo, Guid.Empty, DateTime.UtcNow, true, datos))
            .Tipo.Should().Be("Ignorar");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ZS_incierto(bool prioridad)
    {
        _graph.Incierto = true;
        var registro = new RegistroExportacionFalso();
        var m = Comando(prioridad ? OrigenSalidaComunicacion.PrioridadValidacion : OrigenSalidaComunicacion.Reclamacion) with
        {
            CentroPrioridadId = prioridad ? Guid.NewGuid() : null,
            EnvioReclamacionId = prioridad ? null : Guid.NewGuid(),
        };
        var r = await HandlerNuevo(registro).Handle(m, CancellationToken.None);
        r.Error.Codigo.Should().Be("Envio.ResultadoIncierto");
        var tipos = registro.Filas.Select(f => ActividadDeCentros.Extraer(new ActoAuditado("Mensaje", Guid.Empty, DateTime.UtcNow, true,
            System.Text.Json.JsonSerializer.Serialize(new { criterios = f.Criterios }))).Tipo)
            .Concat(registro.Aceptaciones.Select(a => ActividadDeCentros.Extraer(
                new ActoAuditado("Mensaje", Guid.Empty, a.FechaUtc, true, a.DatosDespues)).Tipo)).ToList();
        tipos.Should().Contain(t => t != "Ignorar", "pudo salir: tiene que quedar duda");
    }

    [Theory]
    [InlineData(OrigenSalidaComunicacion.PrioridadValidacion, true)]
    [InlineData(OrigenSalidaComunicacion.PrioridadValidacion, false)]
    [InlineData(OrigenSalidaComunicacion.Reclamacion, true)]
    [InlineData(OrigenSalidaComunicacion.Reclamacion, false)]
    public async Task Baja_tras_fallo_de_Graph_solo_deja_duda_si_pudo_salir(OrigenSalidaComunicacion origen, bool incierto)
    {
        var registro = new RegistroExportacionFalso();
        var mensaje = Comando(origen) with
        {
            CentroPrioridadId = origen == OrigenSalidaComunicacion.PrioridadValidacion ? ActividadEntreSalidaYRegistroTests.Centro : null,
            EnvioReclamacionId = origen == OrigenSalidaComunicacion.Reclamacion ? Guid.NewGuid() : null,
        };
        _graph.Incierto = incierto;
        _graph.FallaEnvio = !incierto;
        var inicio = DateTime.UtcNow;

        var resultado = await HandlerNuevo(registro).Handle(mensaje, default);

        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Codigo.Should().Be(incierto ? EnvioIncierto.Codigo : "Integraciones.Microsoft365.ErrorEnvio");
        registro.Filas.Should().ContainSingle().Which.Criterios.Should().Contain("intento", "true");
        await ActividadEntreSalidaYRegistroTests.ComprobarSalidaAsync(registro.Aceptaciones,
            mensaje.CentroPrioridadId, mensaje.EnvioReclamacionId, incierto, inicio, _graph.EntregaNuevoUtc);
        if (incierto)
            registro.Aceptaciones.Should().ContainSingle().Which.Accion.Should().Be("SalidaSinConfirmar");
        else
            registro.Aceptaciones.Should().BeEmpty();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Si_cambia_el_actor_o_el_Tenant_propietario_no_se_guarda_la_salida_incierta(bool cambiaActor)
    {
        _graph.Incierto = true;
        var registro = new RegistroExportacionFalso();
        var sesion = new SesionQueCambiaAlEnviar(_graph, cambiaActor);
        var mensaje = Comando(OrigenSalidaComunicacion.PrioridadValidacion) with { CentroPrioridadId = Guid.NewGuid() };

        var resultado = await HandlerNuevo(registro, sesion, sesion).Handle(mensaje, default);

        resultado.Error.Codigo.Should().Be(EnvioIncierto.Codigo);
        sesion.ComprobadoTrasLaEntrega.Should().BeTrue();
        registro.Aceptaciones.Should().BeEmpty();
    }

    private sealed class SesionQueCambiaAlEnviar(Microsoft365GraphClientFalso graph, bool cambiaActor) : IActorAuditoria, ITenantActual
    {
        private readonly ActorAuditoria antes = ActorAuditoria.Normal(Guid.NewGuid());
        private readonly ActorAuditoria despues = ActorAuditoria.Normal(Guid.NewGuid());
        private readonly Guid otroTenant = Guid.NewGuid();
        public Guid? TenantId => !cambiaActor && graph.VecesEnviado > 0 ? otroTenant : Guid.Empty;
        public bool ComprobadoTrasLaEntrega { get; private set; }

        public Task<ActorAuditoria> ObtenerAsync()
        {
            ComprobadoTrasLaEntrega = graph.VecesEnviado > 0;
            return Task.FromResult(cambiaActor && ComprobadoTrasLaEntrega ? despues : antes);
        }

        public ActorAuditoria? ObtenerSiYaEstaResuelto() => null;
    }

    [Fact]
    public async Task La_fila_nunca_lleva_direcciones_completas_asunto_cuerpo_ni_nombre_de_adjunto()
    {
        var registro = new RegistroExportacionFalso();

        await HandlerNuevo(registro).Handle(Comando(), CancellationToken.None);

        var texto = string.Join("|", registro.Filas.Single().Criterios.SelectMany(c => new[] { c.Key, c.Value }));
        texto.Should().NotContainAny("contacto@", "otra@", "copia@", "Asunto", "Cuerpo", "Juan", "12345678Z");
    }

    [Fact]
    public async Task La_fila_se_escribe_antes_de_refrescar_el_token_y_de_enviar()
    {
        // El refresco deja la credencial modificada en el contexto, y el registro real se niega a guardar con cambios
        // pendientes ajenos: si la fila fuera después del token, todo envío con token caducado fallaría.
        int? refrescosAlRegistrar = null, enviosAlRegistrar = null;
        var registro = new RegistroExportacionFalso
        {
            AlRegistrar = () => (refrescosAlRegistrar, enviosAlRegistrar) = (_graph.VecesRefrescado, _graph.VecesEnviado),
        };

        await HandlerNuevo(registro).Handle(Comando(), CancellationToken.None);

        _graph.VecesEnviado.Should().Be(1);
        _graph.VecesRefrescado.Should().Be(1, "sin refresco este test no probaría el orden respecto al token");
        refrescosAlRegistrar.Should().Be(0);
        enviosAlRegistrar.Should().Be(0);
    }

    [Fact]
    public async Task Si_la_fila_no_se_puede_guardar_el_mensaje_nuevo_no_sale()
    {
        var acto = () => HandlerNuevo(new RegistroExportacionFalso { Falla = true }).Handle(Comando(), CancellationToken.None);

        await acto.Should().ThrowAsync<InvalidOperationException>();

        _graph.VecesEnviado.Should().Be(0);
        _conversaciones.Conversaciones.Should().BeEmpty();
    }

    [Fact]
    public async Task Sin_autorizacion_de_buzon_no_queda_fila_de_salida()
    {
        _conexion.Deshabilitar();
        var registro = new RegistroExportacionFalso();

        var resultado = await HandlerNuevo(registro).Handle(Comando(), CancellationToken.None);

        resultado.EsFallido.Should().BeTrue();
        registro.Filas.Should().BeEmpty();
    }

    [Fact]
    public async Task Una_respuesta_enmascara_a_quien_escribio_y_cuenta_sus_adjuntos()
    {
        var conversacion = ConversacionConEntrante();
        var registro = new RegistroExportacionFalso();

        var resultado = await HandlerRespuesta(registro).Handle(
            new ResponderConversacionCommand(
                conversacion.Id, "<p>respuesta</p>", conversacion.Version, [new AdjuntoParaEnviarDto("a.pdf", "application/pdf", new byte[4])]),
            CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue();
        var fila = registro.Filas.Should().ContainSingle().Subject;
        fila.Filas.Should().Be(1);
        fila.Criterios["origen"].Should().Be("Respuesta");
        fila.Criterios["destinatarios"].Should().Be("c***@ejemplo.com");
    }

    /// <summary>La pantalla, el correo y la fila hablan de la misma dirección, se elija la que se elija.</summary>
    [Theory]
    [InlineData(null, "contraparte@ejemplo.com", "c***@ejemplo.com")]
    [InlineData("contraparte@ejemplo.com", "contraparte@ejemplo.com", "c***@ejemplo.com")]
    [InlineData("buzon@otra.example", "buzon@otra.example", "b***@otra.example")]
    public async Task La_respuesta_sale_a_la_direccion_que_queda_en_la_fila(string? anunciada, string destino, string enLaFila)
    {
        var conversacion = ConversacionConEntrante();
        _graph.RemitenteDelOrigen = "contraparte@ejemplo.com";
        _graph.ResponderADelOrigen = ["buzon@otra.example"];
        var registro = new RegistroExportacionFalso();

        var resultado = await HandlerRespuesta(registro).Handle(
            new ResponderConversacionCommand(
                conversacion.Id, "<p>respuesta</p>", conversacion.Version, ResponderA: anunciada, OtraDireccionVista: true),
            CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue();
        _graph.UltimoDestinoRespondido.Should().Be(destino);
        registro.Filas.Should().ContainSingle().Which.Criterios["destinatarios"].Should().Be(enLaFila);
    }

    [Theory]
    [InlineData(null, false, "Integraciones.Microsoft365.PideOtraDireccion")]
    [InlineData("ajena@tercero.example", true, "Integraciones.Microsoft365.DestinatarioAjeno")]
    public async Task Una_respuesta_sin_aviso_o_a_una_direccion_ajena_no_sale_ni_queda_en_el_hilo_ni_en_el_registro(string? anunciada, bool avisada, string codigo)
    {
        var conversacion = ConversacionConEntrante();
        _graph.RemitenteDelOrigen = "contraparte@ejemplo.com";
        _graph.ResponderADelOrigen = ["buzon@otra.example"];

        var registro = new RegistroExportacionFalso();
        var resultado = await HandlerRespuesta(registro).Handle(
            new ResponderConversacionCommand(
                conversacion.Id, "<p>respuesta</p>", conversacion.Version, ResponderA: anunciada, OtraDireccionVista: avisada),
            CancellationToken.None);

        resultado.Error.Codigo.Should().Be(codigo);
        _graph.VecesEnviado.Should().Be(0);
        registro.Filas.Should().BeEmpty("no ha salido nada hacia nadie");
        conversacion.Mensajes.Should().ContainSingle();
    }

    [Fact]
    public async Task La_fila_de_una_respuesta_se_escribe_antes_de_entregarla()
    {
        var conversacion = ConversacionConEntrante();
        int? enviosAlRegistrar = null;
        var registro = new RegistroExportacionFalso { AlRegistrar = () => enviosAlRegistrar = _graph.VecesEnviado };

        await HandlerRespuesta(registro).Handle(
            new ResponderConversacionCommand(conversacion.Id, "<p>respuesta</p>", conversacion.Version), CancellationToken.None);

        _graph.VecesEnviado.Should().Be(1);
        enviosAlRegistrar.Should().Be(0);
    }

    [Fact]
    public async Task Si_la_fila_no_se_puede_guardar_la_respuesta_no_sale()
    {
        var conversacion = ConversacionConEntrante();

        var acto = () => HandlerRespuesta(new RegistroExportacionFalso { Falla = true }).Handle(
            new ResponderConversacionCommand(conversacion.Id, "<p>respuesta</p>", conversacion.Version), CancellationToken.None);

        await acto.Should().ThrowAsync<InvalidOperationException>();
        _graph.VecesEnviado.Should().Be(0);
    }

    [Fact]
    public async Task El_remitente_simulado_de_las_demos_no_deja_fila_porque_nada_sale()
    {
        var conversacion = ConversacionConEntrante(conBuzon: false);
        var registro = new RegistroExportacionFalso();

        var resultado = await HandlerRespuesta(registro, remitenteSimulado: true).Handle(
            new ResponderConversacionCommand(conversacion.Id, "<p>respuesta</p>", conversacion.Version), CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue();
        registro.Filas.Should().BeEmpty();
    }

    [Fact]
    public async Task Si_la_respuesta_sale_y_no_se_guarda_descarta_los_cambios_para_no_bloquear_el_siguiente_envio()
    {
        var conversacion = ConversacionConEntrante();
        var unitOfWork = new UnitOfWorkFalso { ExcepcionAlGuardar = new InvalidOperationException("Fallo simulado de guardado.") };

        var resultado = await HandlerRespuesta(new RegistroExportacionFalso(), unitOfWork: unitOfWork).Handle(
            new ResponderConversacionCommand(conversacion.Id, "<p>respuesta</p>", conversacion.Version), CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue();
        _descarte.VecesDescartado.Should().Be(3, "se intenta registrar tres veces y cada fallo suelta lo suyo");
    }

    private (ResponderConversacionWhatsAppCommandHandler Handler, Conversacion Conversacion) WhatsApp(
        RegistroExportacionFalso registro, UnitOfWorkFalso? unitOfWork = null)
    {
        var conversacion = Conversacion.CrearWhatsApp("+34600111222", _conexion.Id, Guid.NewGuid(), null);
        conversacion.AgregarMensaje(DireccionMensaje.Entrante, CanalConversacion.WhatsApp, "+34600111222", "hola");
        _conversaciones.Agregar(conversacion);
        var (conexiones, _) = Dependencias();
        var lineas = new LineaWhatsAppRepositorioFalso();
        lineas.Agregar(new LineaWhatsApp(_conexion.Id, "111222333", "waba", "+34900000000", "token", ModoAsignacionLinea.GestorFijo, Guid.NewGuid()));
        var handler = new ResponderConversacionWhatsAppCommandHandler(
            _conversaciones, new ComunicacionesQueryContextFalso(), conexiones, lineas, new AlcanceDatosServiceFalso(), _whatsApp, unitOfWork ?? new UnitOfWorkFalso(),
            NullLogger<ResponderConversacionWhatsAppCommandHandler>.Instance, registro, _descarte, MemoriasDePrueba.Crear(), new ActorAuditoriaFijoFalso(), new TenantActualFijoFalso(), new CaeManager.Application.Tests.Clientes.TransaccionDeComandoFalsa());
        return (handler, conversacion);
    }

    [Fact]
    public async Task Una_respuesta_por_WhatsApp_deja_fila_sin_el_telefono()
    {
        var registro = new RegistroExportacionFalso
        {
            AlRegistrar = () => _whatsApp.EnviosRealizados.Should().BeEmpty("la fila se escribe antes de enviar"),
        };
        var (handler, conversacion) = WhatsApp(registro);

        await handler.Handle(new ResponderConversacionWhatsAppCommand(conversacion.Id, "respuesta", conversacion.Version), CancellationToken.None);

        _whatsApp.EnviosRealizados.Should().ContainSingle();
        var fila = registro.Filas.Should().ContainSingle().Subject;
        fila.Criterios["origen"].Should().Be("RespuestaWhatsApp");
        fila.Criterios["destinatarios"].Should().Be("***");
        fila.Criterios.Values.Should().NotContain(valor => valor.Contains("600111222"));
    }

    [Fact]
    public async Task Sin_fila_no_sale_el_WhatsApp()
    {
        var (handler, conversacion) = WhatsApp(new RegistroExportacionFalso { Falla = true });

        var acto = () => handler.Handle(new ResponderConversacionWhatsAppCommand(conversacion.Id, "respuesta", conversacion.Version), CancellationToken.None);

        await acto.Should().ThrowAsync<InvalidOperationException>();
        _whatsApp.EnviosRealizados.Should().BeEmpty();
    }

    [Fact]
    public async Task Si_el_WhatsApp_sale_y_no_se_guarda_descarta_los_cambios()
    {
        var unitOfWork = new UnitOfWorkFalso { ExcepcionAlGuardar = new InvalidOperationException("Fallo simulado de guardado.") };
        var (handler, conversacion) = WhatsApp(new RegistroExportacionFalso(), unitOfWork);

        var resultado = await handler.Handle(new ResponderConversacionWhatsAppCommand(conversacion.Id, "respuesta", conversacion.Version), CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue();
        _descarte.VecesDescartado.Should().Be(3, "se intenta registrar tres veces y cada fallo suelta lo suyo");
    }

    [Fact]
    public async Task Si_el_evento_de_reclamacion_no_se_guarda_descarta_los_cambios()
    {
        var unitOfWork = new UnitOfWorkFalso { ExcepcionAlGuardar = new InvalidOperationException("Fallo simulado de guardado.") };
        var handler = new RegistrarEventoReclamacionEnviadaHandler(
            new EventoConversacionRepositorioFalso(), unitOfWork, NullLogger<RegistrarEventoReclamacionEnviadaHandler>.Instance, _descarte);

        await handler.Handle(new ReclamacionEnviadaEvent(Guid.NewGuid(), Guid.NewGuid()), CancellationToken.None);

        _descarte.VecesDescartado.Should().Be(1);
    }

    [Theory]
    [InlineData("contacto@cliente.com", "c***@cliente.com")]
    [InlineData("  a@b.es ", "a***@b.es")]
    [InlineData("sin-arroba", "***")]
    [InlineData("@solo-dominio.com", "***")]
    [InlineData("solo-local@", "***")]
    [InlineData("", "***")]
    public void Enmascarar_conserva_solo_la_inicial_y_el_dominio(string correo, string esperado) =>
        RegistroSalidaComunicaciones.Enmascarar(correo).Should().Be(esperado);
}
