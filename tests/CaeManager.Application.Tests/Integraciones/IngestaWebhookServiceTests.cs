using CaeManager.Application.Clientes;
using CaeManager.Application.Empresas;
using CaeManager.Application.Integraciones;
using CaeManager.Application.Operaciones;
using CaeManager.Application.Tests.Clientes;
using CaeManager.Application.Tests.Comunicaciones;
using CaeManager.Application.Tests.Common;
using CaeManager.Domain.Common;
using CaeManager.Domain.Comunicaciones;
using CaeManager.Domain.Integraciones;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace CaeManager.Application.Tests.Integraciones;

public class IngestaWebhookServiceTests
{
    [Theory]
    [InlineData(EstadoConversacion.Cerrada, false)]
    [InlineData(EstadoConversacion.Cerrada, true)]
    [InlineData(EstadoConversacion.Resuelta, false)]
    [InlineData(EstadoConversacion.Resuelta, true)]
    [InlineData(EstadoConversacion.EsperandoRespuestaExterna, false)]
    [InlineData(EstadoConversacion.EsperandoRespuestaExterna, true)]
    public async Task El_entrante_continua_un_hilo_cerrado_y_solo_una_respuesta_humana_reabre(
        EstadoConversacion estado, bool automatico)
    {
        var conexion = ConexionHabilitada();
        var conexiones = new ConexionIntegracionRepositorioFalso();
        conexiones.Agregar(conexion);
        var conversaciones = new ConversacionRepositorioFalso();
        var anterior = new Conversacion("Hilo anterior");
        anterior.AsociarConexion(conexion.Id, "hilo");
        anterior.CambiarEstado(estado, DateTime.UtcNow.AddDays(-1));
        conversaciones.Agregar(anterior);
        var graph = new Microsoft365GraphClientFalso
        {
            MensajeIdsADevolver = ["nuevo"],
            MensajeADevolver = new MensajeGraphDto("nuevo", "hilo", "Respuesta", "contacto@ejemplo.test", "Texto",
                DateTime.UtcNow.AddMinutes(-1), [], [], automatico ? [new("Auto-Submitted", "auto-replied")] : [])
        };
        var credenciales = new CredencialIntegracionRepositorioFalso();
        credenciales.Agregar(new CredencialIntegracion(conexion.Id, "refresh"));
        var evento = new EventoWebhook(conexion.Id, "{}");

        await CrearServicio(conexiones, conversaciones, graph, credenciales).ProcesarAsync(evento, CancellationToken.None);

        evento.Estado.Should().Be(EstadoEventoWebhook.Completado);
        if (estado == EstadoConversacion.Cerrada && automatico)
        {
            // El ruido sobre un hilo Cerrado no abre una continuación: se queda en la Cerrada.
            conversaciones.Conversaciones.Should().ContainSingle();
            anterior.Estado.Should().Be(EstadoConversacion.Cerrada);
            anterior.Mensajes.Should().ContainSingle();
        }
        else if (estado == EstadoConversacion.Cerrada)
        {
            anterior.Estado.Should().Be(EstadoConversacion.Cerrada);
            anterior.Mensajes.Should().BeEmpty();
            var nueva = conversaciones.Conversaciones.Should().HaveCount(2).And.Subject.Single(c => c.Id != anterior.Id);
            nueva.ConversacionAnteriorId.Should().Be(anterior.Id);
            nueva.Mensajes.Should().ContainSingle();
        }
        else
        {
            conversaciones.Conversaciones.Should().ContainSingle();
            anterior.Estado.Should().Be(automatico ? estado : EstadoConversacion.Abierta);
            anterior.Mensajes.Should().ContainSingle();
        }
    }

    internal static IngestaWebhookService CrearServicio(
        ConexionIntegracionRepositorioFalso conexionRepositorio,
        ConversacionRepositorioFalso conversacionRepositorio,
        Microsoft365GraphClientFalso graphClient,
        CredencialIntegracionRepositorioFalso? credencialRepositorio = null,
        ResolucionProveedorPlataformaCaeServiceFalso? resolucionPlataforma = null,
        ClasificacionRuidoMensajeRepositorioFalso? clasificacionRuidoRepositorio = null,
        DestinoCartera? responsable = null, IOperacionesQueryContext? operaciones = null, Guid? tenantActual = null,
        ILogger<IngestaWebhookService>? logger = null, IEmpresasQueryContext? empresas = null,
        FileStorageServiceFalso? almacenamiento = null) =>
        new(conexionRepositorio, conversacionRepositorio, graphClient,
            new AccesoGraphService(credencialRepositorio ?? new CredencialIntegracionRepositorioFalso(), graphClient),
            almacenamiento ?? new FileStorageServiceFalso(),
            new SugerenciaVisitaCorreoServiceFalso(),
            new SugerenciaGestionCorreoServiceFalso(),
            new ResolucionParticipanteConversacionServiceFalso(),
            resolucionPlataforma ?? new ResolucionProveedorPlataformaCaeServiceFalso(),
            clasificacionRuidoRepositorio ?? new ClasificacionRuidoMensajeRepositorioFalso(),
            new ClasificacionRuidoMensajeServiceFalso(),
            new RelevanciaCaeServiceFalso(),
            new AlertaCriticaServiceFalso(),
            logger ?? NullLogger<IngestaWebhookService>.Instance, new CaeManager.Application.Tests.Comunicaciones.IntencionConversacionServiceFalso(),
            ResponsableBuzonElegibleDePrueba.Con(responsable, operaciones, tenantActual, empresas: empresas));

    private sealed class GraphConHomonimos : Microsoft365GraphClientFalso, IMicrosoft365GraphClient
    {
        public Error? ErrorAdjunto { get; set; }
        public Error? ErrorPdf { get; set; }

        Task<Result<byte[]>> IMicrosoft365GraphClient.ObtenerContenidoAdjuntoAsync(
            string accessToken, BuzonGraph buzon, string mensajeId, string adjuntoExternoId, CancellationToken cancellationToken) =>
            Task.FromResult((ErrorAdjunto ?? (adjuntoExternoId == "pdf" ? ErrorPdf : null)) is { } error
                ? Result.Fallo<byte[]>(error)
                : Result.Exito<byte[]>(adjuntoExternoId == "otro" ? [2, 1] : [1, 2]));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Completar_distingue_los_homonimos_y_descuenta_cada_copia_una_sola_vez(bool distintoPrimero)
    {
        var conexion = ConexionHabilitada();
        var conexiones = new ConexionIntegracionRepositorioFalso();
        conexiones.Agregar(conexion);
        var credenciales = new CredencialIntegracionRepositorioFalso();
        credenciales.Agregar(new CredencialIntegracion(conexion.Id, "refresh"));
        var conversaciones = new ConversacionRepositorioFalso();
        var hilo = new Conversacion("Solicitud");
        hilo.AsociarConexion(conexion.Id, "hilo");
        conversaciones.Agregar(hilo);
        var mensaje = hilo.AgregarMensaje(DireccionMensaje.Entrante, CanalConversacion.Correo,
            "acceso@example.test", "Adjuntos", mensajeExternoId: "correo");
        var almacen = new FileStorageServiceFalso();
        using var copia = new MemoryStream([1, 2]);
        mensaje.AgregarAdjunto("doc.pdf", "application/pdf", 2, await almacen.GuardarAsync(copia, "doc.pdf"));
        conversaciones.AvisarDeArchivosSinGuardar(mensaje, 2);
        var nombres = distintoPrimero ? new[] { "otro", "original", "copia" } : ["copia", "original", "otro"];
        var graph = new GraphConHomonimos
        {
            MensajeIdsADevolver = ["correo"],
            MensajeADevolver = new MensajeGraphDto("correo", "hilo", "Solicitud", "acceso@example.test", "Adjuntos",
                DateTime.UtcNow, [], nombres.Select(id => new AdjuntoGraphDto(id, "doc.pdf", "application/pdf", 2)).ToList())
        };

        // La misma notificación puede volver a llegar en otro evento.
        for (var i = 0; i < 2; i++)
        {
            var evento = new EventoWebhook(conexion.Id, "{}");
            await CrearServicio(conexiones, conversaciones, graph, credenciales, almacenamiento: almacen)
                .ProcesarAsync(evento, CancellationToken.None);
            evento.Estado.Should().Be(EstadoEventoWebhook.Completado);
        }

        conversaciones.ConArchivosSinGuardar.Should().BeEmpty();
        almacen.ArchivosGuardados.Should().Be(3);
        var contenidos = new List<string>();
        foreach (var adjunto in mensaje.Adjuntos)
        {
            await using var flujo = await almacen.AbrirAsync(adjunto.ArchivoUrl);
            using var memoria = new MemoryStream();
            await flujo.CopyToAsync(memoria);
            contenidos.Add(Convert.ToHexString(memoria.ToArray()));
        }
        contenidos.Should().BeEquivalentTo(["0102", "0102", "0201"]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Una_copia_ilegible_solo_aplaza_sus_homonimos_y_conserva_su_aviso(bool ultimoIntento)
    {
        var conexion = ConexionHabilitada();
        var conexiones = new ConexionIntegracionRepositorioFalso();
        conexiones.Agregar(conexion);
        var credenciales = new CredencialIntegracionRepositorioFalso();
        credenciales.Agregar(new CredencialIntegracion(conexion.Id, "refresh"));
        var conversaciones = new ConversacionRepositorioFalso();
        var hilo = new Conversacion("Solicitud");
        hilo.AsociarConexion(conexion.Id, "hilo");
        conversaciones.Agregar(hilo);
        var mensaje = hilo.AgregarMensaje(DireccionMensaje.Entrante, CanalConversacion.Correo,
            "acceso@example.test", "Adjuntos", mensajeExternoId: "correo");
        var almacen = new FileStorageServiceFalso { ExcepcionAlAbrir = new FileNotFoundException() };
        using var copia = new MemoryStream([1, 2]);
        mensaje.AgregarAdjunto("doc.pdf", "application/pdf", 2, await almacen.GuardarAsync(copia, "doc.pdf"));
        conversaciones.AvisarDeArchivosSinGuardar(mensaje, 2);
        var graph = new GraphConHomonimos
        {
            MensajeIdsADevolver = ["correo"],
            MensajeADevolver = new MensajeGraphDto("correo", "hilo", "Solicitud", "acceso@example.test", "Adjuntos",
                DateTime.UtcNow, [], [new("original", "doc.pdf", "application/pdf", 2),
                    new("otro", "doc.pdf", "application/pdf", 2), new("libre", "libre.pdf", "application/pdf", 2)])
        };
        var evento = new EventoWebhook(conexion.Id, "{}");
        if (ultimoIntento)
            for (var i = 1; i < EventoWebhook.MaximoIntentos; i++)
                evento.RegistrarFallo("fallo anterior");

        await CrearServicio(conexiones, conversaciones, graph, credenciales, almacenamiento: almacen)
            .ProcesarAsync(evento, CancellationToken.None);

        mensaje.Adjuntos.Select(a => a.NombreArchivo).Should().BeEquivalentTo(["doc.pdf", "libre.pdf"]);
        conversaciones.ConArchivosSinGuardar.Should().ContainSingle();
        evento.Estado.Should().Be(ultimoIntento ? EstadoEventoWebhook.Completado : EstadoEventoWebhook.Pendiente);
        if (ultimoIntento) return;

        almacen.ExcepcionAlAbrir = null;
        await CrearServicio(conexiones, conversaciones, graph, credenciales, almacenamiento: almacen)
            .ProcesarAsync(evento, CancellationToken.None);
        conversaciones.ConArchivosSinGuardar.Should().BeEmpty();
        mensaje.Adjuntos.Select(a => a.NombreArchivo).Should().BeEquivalentTo(["doc.pdf", "doc.pdf", "libre.pdf"]);
        evento.Estado.Should().Be(EstadoEventoWebhook.Completado);
    }

    [Theory]
    [InlineData("imagen", 1)]
    [InlineData("otro", 2)]
    public async Task Una_imagen_antigua_sin_marca_solo_se_descuenta_si_coincide_el_contenido(string idImagen, int imagenes)
    {
        var conexion = ConexionHabilitada();
        var conexiones = new ConexionIntegracionRepositorioFalso();
        conexiones.Agregar(conexion);
        var credenciales = new CredencialIntegracionRepositorioFalso();
        credenciales.Agregar(new CredencialIntegracion(conexion.Id, "refresh"));
        var conversaciones = new ConversacionRepositorioFalso();
        var hilo = new Conversacion("Solicitud");
        hilo.AsociarConexion(conexion.Id, "hilo");
        conversaciones.Agregar(hilo);
        const string cuerpo = "<img src=\"cid:foto@1\">";
        var mensaje = hilo.AgregarMensaje(DireccionMensaje.Entrante, CanalConversacion.Correo,
            "acceso@example.test", cuerpo, mensajeExternoId: "correo");
        var almacen = new FileStorageServiceFalso();
        using var copia = new MemoryStream([1, 2]);
        mensaje.AgregarAdjunto("foto.png", "image/png", 2, await almacen.GuardarAsync(copia, "foto.png"), false);
        conversaciones.AvisarDeArchivosSinGuardar(mensaje, 1);
        var imagen = new AdjuntoGraphDto(idImagen, "foto.png", "image/png", 2, IsInline: true, ContentId: "foto@1");
        var pdf = new AdjuntoGraphDto("pdf", "anexo.pdf", "application/pdf", 2);
        var graph = new GraphConHomonimos
        {
            MensajeIdsADevolver = ["correo"],
            MensajeADevolver = new MensajeGraphDto("correo", "hilo", "Solicitud", "acceso@example.test", cuerpo,
                DateTime.UtcNow, [], [imagen, pdf])
        };

        await CrearServicio(conexiones, conversaciones, graph, credenciales, almacenamiento: almacen)
            .ProcesarAsync(new EventoWebhook(conexion.Id, "{}"), CancellationToken.None);

        mensaje.Adjuntos.Count(a => a.NombreArchivo == "foto.png").Should().Be(imagenes);
        mensaje.Adjuntos.Should().ContainSingle(a => a.NombreArchivo == "anexo.pdf");
        conversaciones.ConArchivosSinGuardar.Should().BeEmpty();
    }

    [Theory]
    [InlineData("otro")]
    [InlineData("copia")]
    public async Task Reintentar_el_pdf_no_duplica_la_imagen_historica_ni_su_homonima_en_linea(string segunda)
    {
        var conexion = ConexionHabilitada();
        var conexiones = new ConexionIntegracionRepositorioFalso();
        conexiones.Agregar(conexion);
        var credenciales = new CredencialIntegracionRepositorioFalso();
        credenciales.Agregar(new CredencialIntegracion(conexion.Id, "refresh"));
        var conversaciones = new ConversacionRepositorioFalso();
        var hilo = new Conversacion("Solicitud");
        hilo.AsociarConexion(conexion.Id, "hilo");
        conversaciones.Agregar(hilo);
        const string cuerpo = "<img src=\"cid:foto@1\"><img src=\"cid:foto@2\">";
        var mensaje = hilo.AgregarMensaje(DireccionMensaje.Entrante, CanalConversacion.Correo,
            "acceso@example.test", cuerpo, mensajeExternoId: "correo");
        var almacen = new FileStorageServiceFalso();
        using var copia = new MemoryStream([1, 2]);
        mensaje.AgregarAdjunto("foto.png", "image/png", 2, await almacen.GuardarAsync(copia, "foto.png"), false);
        conversaciones.AvisarDeArchivosSinGuardar(mensaje, 2);
        var graph = new GraphConHomonimos
        {
            MensajeIdsADevolver = ["correo"],
            ErrorPdf = Error.Crear(CodigosErrorMicrosoft365.ErrorRed, "Sin respuesta"),
            MensajeADevolver = new MensajeGraphDto("correo", "hilo", "Solicitud", "acceso@example.test", cuerpo,
                DateTime.UtcNow, [], [new("imagen", "foto.png", "image/png", 2, IsInline: true, ContentId: "foto@1"),
                    new(segunda, "foto.png", "image/png", 2, IsInline: true, ContentId: "foto@2"),
                    new("pdf", "anexo.pdf", "application/pdf", 2)])
        };
        var evento = new EventoWebhook(conexion.Id, "{}");

        await CrearServicio(conexiones, conversaciones, graph, credenciales, almacenamiento: almacen)
            .ProcesarAsync(evento, CancellationToken.None);
        evento.Estado.Should().Be(EstadoEventoWebhook.Pendiente);
        conversaciones.ConArchivosSinGuardar.Should().ContainSingle();
        mensaje.Adjuntos.Select(a => a.IsInline).Should().BeEquivalentTo([false, true]);

        graph.ErrorPdf = null;
        await CrearServicio(conexiones, conversaciones, graph, credenciales, almacenamiento: almacen)
            .ProcesarAsync(evento, CancellationToken.None);
        evento.Estado.Should().Be(EstadoEventoWebhook.Completado);
        mensaje.Adjuntos.Where(a => a.NombreArchivo == "foto.png").Select(a => a.IsInline).Should().BeEquivalentTo([false, true]);
        mensaje.Adjuntos.Should().ContainSingle(a => a.NombreArchivo == "anexo.pdf");
        conversaciones.ConArchivosSinGuardar.Should().BeEmpty();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task La_imagen_del_cuerpo_no_sustituye_al_adjunto_identico(bool yaConstaEnLinea)
    {
        var conexion = ConexionHabilitada();
        var conexiones = new ConexionIntegracionRepositorioFalso();
        conexiones.Agregar(conexion);
        var credenciales = new CredencialIntegracionRepositorioFalso();
        credenciales.Agregar(new CredencialIntegracion(conexion.Id, "refresh"));
        var conversaciones = new ConversacionRepositorioFalso();
        var hilo = new Conversacion("Solicitud");
        hilo.AsociarConexion(conexion.Id, "hilo");
        conversaciones.Agregar(hilo);
        const string cuerpo = "<img src=\"cid:foto@1\">";
        var mensaje = hilo.AgregarMensaje(DireccionMensaje.Entrante, CanalConversacion.Correo,
            "acceso@example.test", cuerpo, mensajeExternoId: "correo");
        var almacen = new FileStorageServiceFalso();
        using var copia = new MemoryStream([1, 2]);
        mensaje.AgregarAdjunto("foto.png", "image/png", 2, await almacen.GuardarAsync(copia, "foto.png"), yaConstaEnLinea);
        conversaciones.AvisarDeArchivosSinGuardar(mensaje, 1);
        var adjunto = new AdjuntoGraphDto("adjunto", "foto.png", "image/png", 2);
        var imagen = new AdjuntoGraphDto("imagen", "foto.png", "image/png", 2, IsInline: true, ContentId: "foto@1");
        var graph = new GraphConHomonimos
        {
            MensajeIdsADevolver = ["correo"],
            MensajeADevolver = new MensajeGraphDto("correo", "hilo", "Solicitud", "acceso@example.test", cuerpo,
                DateTime.UtcNow, [], yaConstaEnLinea ? [adjunto, imagen] : [imagen, adjunto])
        };

        await CrearServicio(conexiones, conversaciones, graph, credenciales, almacenamiento: almacen)
            .ProcesarAsync(new EventoWebhook(conexion.Id, "{}"), CancellationToken.None);

        mensaje.Adjuntos.Select(a => a.IsInline).Should().BeEquivalentTo([true, false]);
        conversaciones.ConArchivosSinGuardar.Should().BeEmpty();
    }

    [Theory]
    [InlineData(false, CodigosErrorMicrosoft365.BuzonNoEncontrado)]
    [InlineData(false, CodigosErrorMicrosoft365.MensajeIncompleto)]
    [InlineData(false, CodigosErrorMicrosoft365.ErrorRed)]
    [InlineData(true, CodigosErrorMicrosoft365.BuzonNoEncontrado)]
    [InlineData(true, "Integraciones.Microsoft365.ErrorApi")]
    public async Task La_lectura_del_buzon_se_reintenta_incluso_en_el_ultimo_intento(bool alDescargar, string codigo)
    {
        var conexion = ConexionHabilitada();
        var conexiones = new ConexionIntegracionRepositorioFalso();
        conexiones.Agregar(conexion);
        var credenciales = new CredencialIntegracionRepositorioFalso();
        credenciales.Agregar(new CredencialIntegracion(conexion.Id, "refresh"));
        var conversaciones = new ConversacionRepositorioFalso();
        var hilo = new Conversacion("Solicitud");
        hilo.AsociarConexion(conexion.Id, "hilo");
        conversaciones.Agregar(hilo);
        var mensaje = hilo.AgregarMensaje(DireccionMensaje.Entrante, CanalConversacion.Correo,
            "acceso@example.test", "Adjunto", mensajeExternoId: "correo");
        conversaciones.AvisarDeArchivosSinGuardar(mensaje, 1);
        var graph = new GraphConHomonimos
        {
            MensajeIdsADevolver = ["correo"],
            MensajeADevolver = new MensajeGraphDto("correo", "hilo", "Solicitud", "acceso@example.test", "Adjunto",
                DateTime.UtcNow, [], [new AdjuntoGraphDto("otro", "doc.pdf", "application/pdf", 2)])
        };
        if (alDescargar) graph.ErrorAdjunto = Error.Crear(codigo, "Fallo de lectura");
        else graph.ErrorLecturaMensaje = Error.Crear(codigo, "Fallo de lectura");
        var evento = new EventoWebhook(conexion.Id, "{}");
        for (var i = 1; i < EventoWebhook.MaximoIntentos; i++)
            evento.RegistrarFallo("fallo anterior");

        await CrearServicio(conexiones, conversaciones, graph, credenciales).ProcesarAsync(evento, CancellationToken.None);

        evento.Estado.Should().Be(EstadoEventoWebhook.Pendiente);
        evento.Intentos.Should().Be(EventoWebhook.MaximoIntentos - 1);
        conversaciones.ConArchivosSinGuardar.Should().ContainSingle();
        mensaje.Adjuntos.Should().BeEmpty();
        graph.ErrorLecturaMensaje = graph.ErrorAdjunto = null;
        await CrearServicio(conexiones, conversaciones, graph, credenciales).ProcesarAsync(evento, CancellationToken.None);
        evento.Estado.Should().Be(EstadoEventoWebhook.Completado);
        mensaje.Adjuntos.Should().ContainSingle();
        conversaciones.ConArchivosSinGuardar.Should().BeEmpty();
    }

    private static ConexionIntegracion ConexionHabilitada(Guid? clienteId = null)
    {
        var conexion = new ConexionIntegracion("cae@cliente.com", "Buzón CAE", clienteId).Verificada();
        return conexion;
    }

    private static readonly DestinoCartera DestinoActivo = new(Activa: true, "GestorCae", null, false);

    private static async Task<Conversacion> IngerirHiloNuevoAsync(
        ConexionIntegracion conexion, ConversacionRepositorioFalso conversaciones,
        DestinoCartera? responsable = null, IOperacionesQueryContext? operaciones = null, Guid? tenantActual = null,
        ILogger<IngestaWebhookService>? logger = null, IEmpresasQueryContext? empresas = null)
    {
        var conexiones = new ConexionIntegracionRepositorioFalso();
        conexiones.Agregar(conexion);
        var graph = new Microsoft365GraphClientFalso
        {
            MensajeIdsADevolver = ["nuevo"],
            MensajeADevolver = new MensajeGraphDto(
                "nuevo", "hilo", "Asunto", "contacto@ejemplo.test", "Texto", DateTime.UtcNow, [], [])
        };
        var credenciales = new CredencialIntegracionRepositorioFalso();
        credenciales.Agregar(new CredencialIntegracion(conexion.Id, "refresh"));

        await CrearServicio(
                conexiones, conversaciones, graph, credenciales, responsable: responsable, operaciones: operaciones,
                tenantActual: tenantActual, logger: logger, empresas: empresas)
            .ProcesarAsync(new EventoWebhook(conexion.Id, "{}"), CancellationToken.None);

        return conversaciones.Conversaciones.Single();
    }

    /// <summary>
    /// Habilitada pero sin la identidad verificada: el evento espera sin gastar intentos (con el backoff normal se
    /// agotarían en minutos y el correo se perdería) y no se ingiere nada.
    /// </summary>
    [Fact]
    public async Task Una_conexion_habilitada_sin_verificar_deja_el_evento_en_espera_sin_gastar_intentos()
    {
        var conexion = new ConexionIntegracion("cae@cliente.com", "Buzón CAE");
        conexion.FijarIdentidadBuzon("inbox-cae");
        var conexiones = new ConexionIntegracionRepositorioFalso();
        conexiones.Agregar(conexion);
        var conversaciones = new ConversacionRepositorioFalso();
        var graph = new Microsoft365GraphClientFalso
        {
            MensajeIdsADevolver = ["nuevo"],
            MensajeADevolver = new MensajeGraphDto("nuevo", "hilo", "Asunto", "contacto@ejemplo.test", "Texto", DateTime.UtcNow, [], []),
        };
        var credenciales = new CredencialIntegracionRepositorioFalso();
        credenciales.Agregar(new CredencialIntegracion(conexion.Id, "refresh"));
        var evento = new EventoWebhook(conexion.Id, "{}");
        var servicio = CrearServicio(conexiones, conversaciones, graph, credenciales);

        for (var i = 0; i < EventoWebhook.MaximoIntentos + 1; i++)
        {
            evento.MarcarEnProceso();
            await servicio.ProcesarAsync(evento, CancellationToken.None);
        }

        evento.Estado.Should().Be(EstadoEventoWebhook.Pendiente);
        evento.Intentos.Should().Be(0);
        evento.ErrorProcesado.Should().Be(IngestaWebhookService.MotivoEsperaVerificacion);
        evento.SiguienteIntentoEnUtc.Should().BeAfter(DateTime.UtcNow.AddMinutes(10));
        conversaciones.Conversaciones.Should().BeEmpty();
    }

    /// <summary>
    /// Puerta antes de cada lectura: la instancia cargada dice operativa, pero tras el primer mensaje otro proceso pasó
    /// la conexión a ConError. El segundo no se lee de Graph y el evento espera sin gastar intentos.
    /// </summary>
    [Fact]
    public async Task Si_la_conexion_deja_de_estar_operativa_entre_mensajes_no_lee_el_siguiente_y_el_evento_espera()
    {
        var conexion = new ConexionIntegracion("cae@operador.test", "Buzón CAE").Verificada();
        var conexiones = new ConexionIntegracionRepositorioFalso();
        conexiones.Agregar(conexion);
        conexiones.AlReleer = vez =>
        {
            if (vez == 2)
                conexiones.NoOperativasEnBase.Add(conexion.Id);
        };
        var conversaciones = new ConversacionRepositorioFalso();
        var graph = new Microsoft365GraphClientFalso
        {
            MensajeIdsADevolver = ["primero", "segundo"],
            MensajesPorId =
            {
                ["primero"] = new MensajeGraphDto("primero", "hilo-1", "Asunto", "contacto@tenant.com", "Texto", DateTime.UtcNow, [], []),
                ["segundo"] = new MensajeGraphDto("segundo", "hilo-2", "Otro", "contacto@tenant.com", "Texto", DateTime.UtcNow, [], []),
            },
        };
        var credenciales = new CredencialIntegracionRepositorioFalso();
        credenciales.Agregar(new CredencialIntegracion(conexion.Id, "refresh"));
        var evento = new EventoWebhook(conexion.Id, "{}");
        evento.MarcarEnProceso();

        await CrearServicio(conexiones, conversaciones, graph, credenciales).ProcesarAsync(evento, CancellationToken.None);

        conversaciones.Conversaciones.Should().ContainSingle().Which.HiloExternoId.Should().Be("hilo-1");
        conexiones.VecesReleido.Should().Be(2);
        evento.Estado.Should().Be(EstadoEventoWebhook.Pendiente);
        evento.Intentos.Should().Be(0);
    }

    /// <summary>
    /// Una notificación que esperaba en la cola cuando la conexión cayó se descarta (ConError), pero su correo es
    /// anterior a la marca de la caída, y Graph pudo tardar hasta cuatro horas en entregarla: la marca retrocede a su
    /// recepción menos cuatro horas para que el aviso de Conexiones cubra ese correo.
    /// </summary>
    [Fact]
    public async Task Descartar_una_notificacion_anterior_a_la_caida_retrocede_la_marca_a_su_recepcion_menos_cuatro_horas()
    {
        var conexion = new ConexionIntegracion("cae@operador.test", "Buzón CAE").Verificada();
        var evento = new EventoWebhook(conexion.Id, "{}");
        conexion.MarcarConError("refresh token caducado", evento.FechaRecepcionUtc.AddMinutes(30));
        var conexiones = new ConexionIntegracionRepositorioFalso();
        conexiones.Agregar(conexion);
        var conversaciones = new ConversacionRepositorioFalso();
        var graph = new Microsoft365GraphClientFalso { MensajeIdsADevolver = ["nuevo"] };
        evento.MarcarEnProceso();

        await CrearServicio(conexiones, conversaciones, graph, new CredencialIntegracionRepositorioFalso())
            .ProcesarAsync(evento, CancellationToken.None);

        evento.Estado.Should().Be(EstadoEventoWebhook.Completado);
        conversaciones.Conversaciones.Should().BeEmpty();
        conexion.HuecoPendienteDesdeUtc.Should().Be(evento.FechaRecepcionUtc - ConexionIntegracion.RetrasoMaximoNotificacion);
    }

    [Fact]
    public async Task Una_conexion_verificada_ingiere_el_evento_que_estaba_en_espera()
    {
        var conexion = new ConexionIntegracion("cae@cliente.com", "Buzón CAE");
        conexion.FijarIdentidadBuzon("inbox-cae");
        var conversaciones = new ConversacionRepositorioFalso();
        var conexiones = new ConexionIntegracionRepositorioFalso();
        conexiones.Agregar(conexion);
        var graph = new Microsoft365GraphClientFalso
        {
            MensajeIdsADevolver = ["nuevo"],
            MensajeADevolver = new MensajeGraphDto("nuevo", "hilo", "Asunto", "contacto@ejemplo.test", "Texto", DateTime.UtcNow, [], []),
        };
        var credenciales = new CredencialIntegracionRepositorioFalso();
        credenciales.Agregar(new CredencialIntegracion(conexion.Id, "refresh"));
        var evento = new EventoWebhook(conexion.Id, "{}");
        var servicio = CrearServicio(conexiones, conversaciones, graph, credenciales);
        evento.MarcarEnProceso();
        await servicio.ProcesarAsync(evento, CancellationToken.None);

        conexion.MarcarIdentidadVerificada(DateTime.UtcNow);
        evento.MarcarEnProceso();
        await servicio.ProcesarAsync(evento, CancellationToken.None);

        evento.Estado.Should().Be(EstadoEventoWebhook.Completado);
        conversaciones.Conversaciones.Should().ContainSingle();
    }

    [Fact]
    public async Task La_conversacion_nueva_nace_asignada_al_responsable_del_buzon()
    {
        var responsable = Guid.NewGuid();
        var conexion = ConexionHabilitada();
        conexion.FijarResponsable(responsable);

        var conversacion = await IngerirHiloNuevoAsync(conexion, new ConversacionRepositorioFalso(), DestinoActivo);

        conversacion.EjecutivoAsignadoId.Should().Be(responsable);
    }

    [Fact]
    public async Task La_conversacion_del_buzon_personal_nace_asignada_a_su_propietario()
    {
        var propietario = Guid.NewGuid();
        var conexion = new ConexionIntegracion("gestor@ejemplo.test", "Personal", gestorPropietarioId: propietario).Verificada();

        var conversacion = await IngerirHiloNuevoAsync(conexion, new ConversacionRepositorioFalso(), DestinoActivo);

        conversacion.EjecutivoAsignadoId.Should().Be(propietario);
    }

    [Fact]
    public async Task Un_buzon_sin_responsable_deja_la_conversacion_sin_asignar()
    {
        var conversacion = await IngerirHiloNuevoAsync(ConexionHabilitada(), new ConversacionRepositorioFalso(), DestinoActivo);

        conversacion.EjecutivoAsignadoId.Should().BeNull();
    }

    [Theory]
    [InlineData(false)] // Ya no alcanzable desde el Tenant.
    [InlineData(true)] // Cuenta desactivada.
    public async Task Un_responsable_que_no_puede_atenderla_no_se_asigna(bool alcanzable)
    {
        var conexion = ConexionHabilitada();
        conexion.FijarResponsable(Guid.NewGuid());

        var conversacion = await IngerirHiloNuevoAsync(
            conexion, new ConversacionRepositorioFalso(), alcanzable ? DestinoActivo with { Activa = false } : null);

        conversacion.EjecutivoAsignadoId.Should().BeNull();
    }

    private sealed class LogDeAvisos : ILogger<IngestaWebhookService>
    {
        public List<(LogLevel Nivel, string Mensaje)> Entradas { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Entradas.Add((logLevel, formatter(state, exception)));
    }

    [Theory]
    [InlineData("Cliente", "RolSinGestion")]
    [InlineData("GestorCae", "SinCarteraSobreLaEmpresa")]
    public async Task Quien_ya_no_puede_atender_la_Empresa_deja_la_conversacion_sin_asignar_con_motivo_en_el_log(
        string rol, string motivo)
    {
        var tenant = Guid.NewGuid();
        var responsable = Guid.NewGuid();
        var conexion = ConexionHabilitada(Guid.NewGuid());
        conexion.FijarResponsable(responsable);
        var log = new LogDeAvisos();

        var conversacion = await IngerirHiloNuevoAsync(
            conexion, new ConversacionRepositorioFalso(), new DestinoCartera(true, rol, null, false, tenant),
            tenantActual: tenant, logger: log);

        conversacion.EjecutivoAsignadoId.Should().BeNull();
        log.Entradas.Should().ContainSingle(e => e.Nivel == LogLevel.Warning && e.Mensaje.Contains(motivo)
            && e.Mensaje.Contains(responsable.ToString()) && e.Mensaje.Contains(conexion.Id.ToString()));
    }

    [Fact]
    public async Task Un_Gestor_CAE_con_cartera_vigente_recibe_la_conversacion_de_la_Empresa_del_buzon()
    {
        var tenant = Guid.NewGuid();
        var responsable = Guid.NewGuid();
        var empresa = ResponsableBuzonElegibleDePrueba.ClienteEmpresarial();
        var conexion = ConexionHabilitada(empresa.Id);
        conexion.FijarResponsable(responsable);

        var conversacion = await IngerirHiloNuevoAsync(
            conexion, new ConversacionRepositorioFalso(), new DestinoCartera(true, "GestorCae", null, false, tenant),
            ResponsableBuzonElegibleDePrueba.CarteraUniversal(tenant, responsable), tenant,
            empresas: ResponsableBuzonElegibleDePrueba.EmpresasDelTenant(empresa));

        conversacion.EjecutivoAsignadoId.Should().Be(responsable);
    }

    [Fact]
    public async Task Una_cartera_universal_deja_sin_asignar_con_motivo_la_conversacion_de_una_Empresa_sin_discriminador()
    {
        var tenant = Guid.NewGuid();
        var responsable = Guid.NewGuid();
        var empresa = ResponsableBuzonElegibleDePrueba.SinDiscriminador();
        var conexion = ConexionHabilitada(empresa.Id);
        conexion.FijarResponsable(responsable);
        var log = new LogDeAvisos();

        var conversacion = await IngerirHiloNuevoAsync(
            conexion, new ConversacionRepositorioFalso(), new DestinoCartera(true, "GestorCae", null, false, tenant),
            ResponsableBuzonElegibleDePrueba.CarteraUniversal(tenant, responsable), tenant, log,
            ResponsableBuzonElegibleDePrueba.EmpresasDelTenant(empresa));

        conversacion.EjecutivoAsignadoId.Should().BeNull();
        log.Entradas.Should().ContainSingle(e => e.Nivel == LogLevel.Warning && e.Mensaje.Contains("SinCarteraSobreLaEmpresa"));
    }

    [Fact]
    public async Task Una_operacion_universal_da_la_conversacion_de_un_Cliente_empresarial_al_Coordinador_CAE_delegado()
    {
        var tenant = Guid.NewGuid();
        var operador = Guid.NewGuid();
        var responsable = Guid.NewGuid();
        var empresa = ResponsableBuzonElegibleDePrueba.ClienteEmpresarial();
        var conexion = ConexionHabilitada(empresa.Id);
        conexion.FijarResponsable(responsable);

        var conversacion = await IngerirHiloNuevoAsync(
            conexion, new ConversacionRepositorioFalso(), new DestinoCartera(true, "CoordinadorCae", null, true, operador, "CoordinadorCae"),
            ResponsableBuzonElegibleDePrueba.OperacionUniversal(tenant, operador), tenant,
            empresas: ResponsableBuzonElegibleDePrueba.EmpresasDelTenant(empresa));

        conversacion.EjecutivoAsignadoId.Should().Be(responsable);
    }

    [Fact]
    public async Task Una_operacion_universal_deja_sin_asignar_con_motivo_la_conversacion_de_una_Empresa_sin_discriminador()
    {
        var tenant = Guid.NewGuid();
        var operador = Guid.NewGuid();
        var empresa = ResponsableBuzonElegibleDePrueba.SinDiscriminador();
        var conexion = ConexionHabilitada(empresa.Id);
        conexion.FijarResponsable(Guid.NewGuid());
        var log = new LogDeAvisos();

        var conversacion = await IngerirHiloNuevoAsync(
            conexion, new ConversacionRepositorioFalso(), new DestinoCartera(true, "CoordinadorCae", null, true, operador, "CoordinadorCae"),
            ResponsableBuzonElegibleDePrueba.OperacionUniversal(tenant, operador), tenant, log,
            ResponsableBuzonElegibleDePrueba.EmpresasDelTenant(empresa));

        conversacion.EjecutivoAsignadoId.Should().BeNull();
        log.Entradas.Should().ContainSingle(e => e.Nivel == LogLevel.Warning && e.Mensaje.Contains("SinCarteraSobreLaEmpresa"));
    }

    [Fact]
    public async Task Un_mensaje_en_un_hilo_ya_abierto_no_reasigna_la_conversacion()
    {
        var gestora = Guid.NewGuid();
        var conexion = ConexionHabilitada();
        conexion.FijarResponsable(Guid.NewGuid());
        var existente = new Conversacion("Asunto");
        existente.AsociarConexion(conexion.Id, "hilo");
        existente.Asignar(gestora);
        var conversaciones = new ConversacionRepositorioFalso();
        conversaciones.Agregar(existente);

        await IngerirHiloNuevoAsync(conexion, conversaciones);

        existente.EjecutivoAsignadoId.Should().Be(gestora);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)] // Un responsable fijado después no entra en un hilo que seguía sin asignar.
    public async Task La_continuacion_de_un_hilo_cerrado_conserva_su_asignacion(bool estabaAsignada)
    {
        Guid? gestora = estabaAsignada ? Guid.NewGuid() : null;
        var conexion = ConexionHabilitada();
        conexion.FijarResponsable(Guid.NewGuid());
        var anterior = new Conversacion("Asunto");
        anterior.AsociarConexion(conexion.Id, "hilo");
        if (gestora is { } asignada)
            anterior.Asignar(asignada);
        anterior.CambiarEstado(EstadoConversacion.Cerrada, DateTime.UtcNow.AddDays(-1));
        var conversaciones = new ConversacionRepositorioFalso();
        conversaciones.Agregar(anterior);
        var conexiones = new ConexionIntegracionRepositorioFalso();
        conexiones.Agregar(conexion);
        var graph = new Microsoft365GraphClientFalso
        {
            MensajeIdsADevolver = ["nuevo"],
            MensajeADevolver = new MensajeGraphDto(
                "nuevo", "hilo", "Asunto", "contacto@ejemplo.test", "Texto", DateTime.UtcNow, [], [])
        };
        var credenciales = new CredencialIntegracionRepositorioFalso();
        credenciales.Agregar(new CredencialIntegracion(conexion.Id, "refresh"));

        await CrearServicio(conexiones, conversaciones, graph, credenciales, responsable: DestinoActivo)
            .ProcesarAsync(new EventoWebhook(conexion.Id, "{}"), CancellationToken.None);

        conversaciones.Conversaciones.Single(c => c.Id != anterior.Id).EjecutivoAsignadoId.Should().Be(gestora);
    }

    [Fact]
    public async Task Crea_una_conversacion_nueva_para_un_hilo_no_visto_antes()
    {
        var clienteId = Guid.NewGuid();
        var conexion = ConexionHabilitada(clienteId);
        var conexionRepositorio = new ConexionIntegracionRepositorioFalso();
        conexionRepositorio.Agregar(conexion);
        var conversacionRepositorio = new ConversacionRepositorioFalso();
        var graphClient = new Microsoft365GraphClientFalso
        {
            MensajeIdsADevolver = ["graph-msg-1"],
            MensajeADevolver = new MensajeGraphDto(
                "graph-msg-1", "graph-thread-1", "Duda sobre CAE", "cliente@ejemplo.com", "<p>hola</p>", DateTime.UtcNow,
                [new ParticipanteGraphDto("cliente@ejemplo.com", RolParticipante.De)], []),
        };
        var credencialRepositorio = new CredencialIntegracionRepositorioFalso();
        credencialRepositorio.Agregar(new CredencialIntegracion(conexion.Id, "refresh-token"));
        var servicio = CrearServicio(conexionRepositorio, conversacionRepositorio, graphClient, credencialRepositorio);
        var evento = new EventoWebhook(conexion.Id, "{\"value\":[{}]}");

        await servicio.ProcesarAsync(evento, CancellationToken.None);

        evento.Estado.Should().Be(EstadoEventoWebhook.Completado);
        evento.ErrorProcesado.Should().BeNull();
        conversacionRepositorio.Conversaciones.Should().ContainSingle();
        var conversacion = conversacionRepositorio.Conversaciones[0];
        conversacion.HiloExternoId.Should().Be("graph-thread-1");
        conversacion.ClienteId.Should().Be(clienteId);
        conversacion.Mensajes.Should().ContainSingle(m => m.MensajeExternoId == "graph-msg-1");
    }

    private static (ConexionIntegracion Conexion, ConexionIntegracionRepositorioFalso Repositorio) ConexionCompartida()
    {
        var conexion = ConexionIntegracion.CrearBuzonCompartido(
            "cae@operador.test", "Buzón CAE", "11111111-2222-3333-4444-555555555555", Guid.NewGuid()).Verificada();
        var repositorio = new ConexionIntegracionRepositorioFalso();
        repositorio.Agregar(conexion);
        return (conexion, repositorio);
    }

    [Fact]
    public async Task Un_aviso_sin_id_abre_un_hueco_y_se_ingiere_el_resto_una_sola_vez()
    {
        var (conexion, conexiones) = ConexionCompartida();
        var conversaciones = new ConversacionRepositorioFalso();
        var graph = new Microsoft365GraphClientFalso
        {
            MensajeIdsADevolver = [null, "m", "m"],
            MensajeADevolver = new MensajeGraphDto(
                "m", "hilo", "Asunto", "origen@ejemplo.test", "Hola", DateTime.UtcNow,
                [new ParticipanteGraphDto("origen@ejemplo.test", RolParticipante.De)], []),
        };
        var evento = new EventoWebhook(conexion.Id, "{}");

        await CrearServicio(conexiones, conversaciones, graph).ProcesarAsync(evento, CancellationToken.None);

        conexion.HuecoPendienteDesdeUtc.Should().Be(evento.FechaRecepcionUtc - ConexionIntegracion.RetrasoMaximoNotificacion);
        evento.Estado.Should().Be(EstadoEventoWebhook.Completado);
        conversaciones.Conversaciones.Should().ContainSingle().Which.Mensajes.Should().ContainSingle(m => m.MensajeExternoId == "m");
        graph.BuzonesUsados.Should().ContainSingle();

        var eventos = new EventoWebhookRepositorioFalso();
        var suscripciones = new SuscripcionWebhookRepositorioFalso();
        suscripciones.Agregar(new SuscripcionWebhook(conexion.Id, "sub-1", "estado", DateTime.UtcNow.AddDays(2)));
        var recuperacion = new RecuperacionHuecoCorreoService(conexiones, eventos, conversaciones, suscripciones, graph,
            new AccesoGraphService(new CredencialIntegracionRepositorioFalso(), graph), new UnitOfWorkFalso(),
            new CerrojoVerificacionBuzonFalso(), new DescarteCambiosPendientesFalso(), NullLogger<RecuperacionHuecoCorreoService>.Instance);
        var fecha = evento.FechaRecepcionUtc.AddMinutes(-5);
        graph.PaginasRecibidos.Add(Result.Exito(new PaginaMensajesRecibidosGraphDto(
            [new("m", fecha), new("omitido", fecha.AddMinutes(1))], false)));

        (await recuperacion.RecuperarConexionAsync(conexion.Id, CancellationToken.None)).Should().Be(ResultadoRecuperacionHueco.PendienteIngesta);
        var pendiente = eventos.Eventos.Should().ContainSingle().Which;
        pendiente.PayloadCrudo.Should().Be("recuperacion:omitido");
        graph.MensajesPorId["omitido"] = graph.MensajeADevolver! with { MensajeExternoId = "omitido", HiloExternoId = "otro" };
        pendiente.MarcarEnProceso();
        await CrearServicio(conexiones, conversaciones, graph).ProcesarAsync(pendiente, CancellationToken.None);

        (await recuperacion.RecuperarConexionAsync(conexion.Id, CancellationToken.None)).Should().Be(ResultadoRecuperacionHueco.Limpiada);
        conversaciones.Conversaciones.SelectMany(c => c.Mensajes).Select(m => m.MensajeExternoId)
            .Should().BeEquivalentTo(["m", "omitido"]);
    }

    /// <summary>Un buzón compartido se lee por <c>users/{buzón}</c> con el token de aplicación, sin credencial de nadie.</summary>
    [Fact]
    public async Task Ingiere_un_mensaje_de_un_buzon_compartido_con_el_token_de_aplicacion()
    {
        var (conexion, conexiones) = ConexionCompartida();
        var conversaciones = new ConversacionRepositorioFalso();
        var graph = new Microsoft365GraphClientFalso
        {
            MensajeIdsADevolver = ["compartido-1"],
            MensajeADevolver = new MensajeGraphDto(
                "compartido-1", "hilo-compartido", "Documentación", "contratista@ejemplo.test", "<p>adjunto</p>", DateTime.UtcNow,
                [new ParticipanteGraphDto("contratista@ejemplo.test", RolParticipante.De)], []),
        };
        var evento = new EventoWebhook(conexion.Id, "{\"value\":[{}]}");

        await CrearServicio(conexiones, conversaciones, graph).ProcesarAsync(evento, CancellationToken.None);

        evento.Estado.Should().Be(EstadoEventoWebhook.Completado);
        conversaciones.Conversaciones.Should().ContainSingle().Which.Mensajes.Should().ContainSingle(m => m.MensajeExternoId == "compartido-1");
        graph.DirectoriosConTokenDeAplicacion.Should().Equal("11111111-2222-3333-4444-555555555555");
        graph.VecesRefrescado.Should().Be(0, "un compartido nunca cae en el token de una persona");
        graph.BuzonesUsados.Should().OnlyContain(b => b == new BuzonGraph("cae@operador.test", true));
    }

    /// <summary>
    /// Un fallo de lectura que no es un 404 (403, 429, 5xx, timeout) no puede tomarse por un mensaje borrado:
    /// el evento queda para reintento y el mensaje no se pierde.
    /// </summary>
    [Fact]
    public async Task Un_fallo_transitorio_al_leer_el_mensaje_deja_el_evento_para_reintento()
    {
        var (conexion, conexiones) = ConexionCompartida();
        var conversaciones = new ConversacionRepositorioFalso();
        var graph = new Microsoft365GraphClientFalso
        {
            MensajeIdsADevolver = ["compartido-1"],
            ErrorLecturaMensaje = Error.Crear("Integraciones.Microsoft365.ErrorApi", "429"),
        };
        var evento = new EventoWebhook(conexion.Id, "{\"value\":[{}]}");

        await CrearServicio(conexiones, conversaciones, graph).ProcesarAsync(evento, CancellationToken.None);

        evento.Estado.Should().Be(EstadoEventoWebhook.Pendiente);
        evento.ErrorProcesado.Should().NotBeNullOrEmpty();
        conversaciones.Conversaciones.Should().BeEmpty();
    }

    /// <summary>
    /// Un mensaje que no se puede leer no bloquea a los siguientes del mismo evento: el sano se ingiere y el evento
    /// queda para reintento por el otro.
    /// </summary>
    [Fact]
    public async Task Cada_lectura_fallida_registra_su_id_y_codigo_sin_impedir_ingerir_el_resto_del_lote()
    {
        var (conexion, conexiones) = ConexionCompartida();
        var conversaciones = new ConversacionRepositorioFalso();
        var registro = new RegistroQueCapturaTodo<IngestaWebhookService>();
        var graph = new Microsoft365GraphClientFalso { MensajeIdsADevolver = ["roto", "sano", "sin-red"] };
        graph.ErroresLecturaPorId["roto"] = Error.Crear("Integraciones.Microsoft365.ErrorApi", "403 para persona@example.test");
        graph.ErroresLecturaPorId["sin-red"] = Error.Crear(CodigosErrorMicrosoft365.ErrorRed, "Sin respuesta para otra@example.test");
        graph.MensajesPorId["sano"] = new MensajeGraphDto(
            "sano", "hilo-sano", "Documentación", "contratista@ejemplo.test", "<p>ok</p>", DateTime.UtcNow,
            [new ParticipanteGraphDto("contratista@ejemplo.test", RolParticipante.De)], []);
        var evento = new EventoWebhook(conexion.Id, "{\"value\":[{}]}");

        await CrearServicio(conexiones, conversaciones, graph, logger: registro).ProcesarAsync(evento, CancellationToken.None);

        registro.DebeEstarLimpioDeDatosPersonales("403 para", "Sin respuesta para", "persona@example.test", "otra@example.test");
        var avisos = registro.Entradas.Where(e => e.Nivel == LogLevel.Warning && e.Contenido.Contains("MensajeId=")).ToList();
        avisos.Should().HaveCount(2);
        avisos.Should().ContainSingle(e => e.Contenido.Contains("MensajeId=roto ")
            && e.Contenido.Contains("CodigoError=Integraciones.Microsoft365.ErrorApi"));
        avisos.Should().ContainSingle(e => e.Contenido.Contains("MensajeId=sin-red ")
            && e.Contenido.Contains($"CodigoError={CodigosErrorMicrosoft365.ErrorRed}"));
        conversaciones.Conversaciones.Should().ContainSingle().Which.Mensajes.Should().ContainSingle(m => m.MensajeExternoId == "sano");
        evento.Estado.Should().Be(EstadoEventoWebhook.Pendiente);
        evento.ErrorProcesado.Should().Be("No se pudo procesar el evento de webhook de Microsoft 365.");
    }

    [Fact]
    public async Task Un_mensaje_borrado_antes_de_leerlo_se_salta_sin_reintento()
    {
        var (conexion, conexiones) = ConexionCompartida();
        var conversaciones = new ConversacionRepositorioFalso();
        var graph = new Microsoft365GraphClientFalso { MensajeIdsADevolver = ["borrado"] };
        var evento = new EventoWebhook(conexion.Id, "{\"value\":[{}]}");

        await CrearServicio(conexiones, conversaciones, graph).ProcesarAsync(evento, CancellationToken.None);

        evento.Estado.Should().Be(EstadoEventoWebhook.Completado);
        conversaciones.Conversaciones.Should().BeEmpty();
    }

    [Fact]
    public async Task Reutiliza_la_conversacion_existente_del_mismo_hilo_externo()
    {
        var conexion = ConexionHabilitada();
        var conexionRepositorio = new ConexionIntegracionRepositorioFalso();
        conexionRepositorio.Agregar(conexion);
        var conversacionExistente = new Conversacion("Duda sobre CAE");
        conversacionExistente.AsociarConexion(conexion.Id, "graph-thread-1");
        var conversacionRepositorio = new ConversacionRepositorioFalso();
        conversacionRepositorio.Agregar(conversacionExistente);
        var graphClient = new Microsoft365GraphClientFalso
        {
            MensajeIdsADevolver = ["graph-msg-2"],
            MensajeADevolver = new MensajeGraphDto(
                "graph-msg-2", "graph-thread-1", "Duda sobre CAE", "cliente@ejemplo.com", "<p>otra vez</p>", DateTime.UtcNow, [], []),
        };
        var credencialRepositorio = new CredencialIntegracionRepositorioFalso();
        credencialRepositorio.Agregar(new CredencialIntegracion(conexion.Id, "refresh-token"));
        var servicio = CrearServicio(conexionRepositorio, conversacionRepositorio, graphClient, credencialRepositorio);
        var evento = new EventoWebhook(conexion.Id, "{\"value\":[{}]}");

        await servicio.ProcesarAsync(evento, CancellationToken.None);

        conversacionRepositorio.Conversaciones.Should().ContainSingle();
        conversacionExistente.Mensajes.Should().ContainSingle(m => m.MensajeExternoId == "graph-msg-2");
    }

    [Fact]
    public async Task Si_falla_la_consulta_local_al_completar_se_agotan_los_intentos_y_queda_el_aviso()
    {
        var conexion = ConexionHabilitada();
        var conexiones = new ConexionIntegracionRepositorioFalso();
        conexiones.Agregar(conexion);
        var hilo = new Conversacion("Duda sobre CAE");
        hilo.AsociarConexion(conexion.Id, "hilo");
        hilo.AgregarMensaje(DireccionMensaje.Entrante, CanalConversacion.Correo, "ana@example.invalid", "Texto", mensajeExternoId: "msg");
        var conversaciones = new ConversacionRepositorioFalso { FallaConsultaDeArchivosSinGuardar = true };
        conversaciones.Agregar(hilo);
        conversaciones.AvisarDeArchivosSinGuardar(hilo.Mensajes.Single(), 1);
        var graph = new Microsoft365GraphClientFalso { MensajeIdsADevolver = ["msg"] };
        var credenciales = new CredencialIntegracionRepositorioFalso();
        credenciales.Agregar(new CredencialIntegracion(conexion.Id, "refresh"));
        var evento = new EventoWebhook(conexion.Id, "{\"value\":[{}]}");

        for (var intento = 1; intento <= EventoWebhook.MaximoIntentos; intento++)
        {
            await CrearServicio(conexiones, conversaciones, graph, credenciales).ProcesarAsync(evento, default);
            evento.Estado.Should().Be(intento == EventoWebhook.MaximoIntentos
                ? EstadoEventoWebhook.Completado : EstadoEventoWebhook.Pendiente);
            conversaciones.ConArchivosSinGuardar.Should().ContainSingle();
        }
    }

    [Fact]
    public async Task Ignora_un_mensaje_ya_ingerido_por_idempotencia()
    {
        var conexion = ConexionHabilitada();
        var conexionRepositorio = new ConexionIntegracionRepositorioFalso();
        conexionRepositorio.Agregar(conexion);
        var conversacionExistente = new Conversacion("Duda sobre CAE");
        conversacionExistente.AsociarConexion(conexion.Id, "graph-thread-1");
        conversacionExistente.AgregarMensaje(DireccionMensaje.Entrante, CanalConversacion.Correo, "cliente@ejemplo.com", "<p>ya estaba</p>", mensajeExternoId: "graph-msg-1");
        var conversacionRepositorio = new ConversacionRepositorioFalso();
        conversacionRepositorio.Agregar(conversacionExistente);
        var graphClient = new Microsoft365GraphClientFalso
        {
            MensajeIdsADevolver = ["graph-msg-1"], // Graph reenvía la misma notificación
            MensajeADevolver = new MensajeGraphDto(
                "graph-msg-1", "graph-thread-1", "Duda sobre CAE", "cliente@ejemplo.com", "<p>ya estaba</p>", DateTime.UtcNow, [], []),
        };
        var credencialRepositorio = new CredencialIntegracionRepositorioFalso();
        credencialRepositorio.Agregar(new CredencialIntegracion(conexion.Id, "refresh-token"));
        var servicio = CrearServicio(conexionRepositorio, conversacionRepositorio, graphClient, credencialRepositorio);
        var evento = new EventoWebhook(conexion.Id, "{\"value\":[{}]}");

        await servicio.ProcesarAsync(evento, CancellationToken.None);

        evento.Estado.Should().Be(EstadoEventoWebhook.Completado);
        evento.ErrorProcesado.Should().BeNull();
        conversacionExistente.Mensajes.Should().ContainSingle();
    }

    /// <summary>
    /// Issue #2124: un Id ya ingerido no se pide a Graph. Si se pidiera, el 429 simulado haría fallar el evento; la
    /// recuperación del hueco que vuelve a listar tras anularse no cuesta así una llamada por mensaje ya ingerido.
    /// </summary>
    [Fact]
    public async Task Un_mensaje_ya_ingerido_no_se_pide_a_Graph()
    {
        var conexion = ConexionHabilitada();
        var conexionRepositorio = new ConexionIntegracionRepositorioFalso();
        conexionRepositorio.Agregar(conexion);
        var conversacionExistente = new Conversacion("Duda sobre CAE");
        conversacionExistente.AsociarConexion(conexion.Id, "graph-thread-1");
        conversacionExistente.AgregarMensaje(DireccionMensaje.Entrante, CanalConversacion.Correo, "cliente@ejemplo.com", "<p>ya estaba</p>", mensajeExternoId: "graph-msg-1");
        var conversacionRepositorio = new ConversacionRepositorioFalso();
        conversacionRepositorio.Agregar(conversacionExistente);
        var graphClient = new Microsoft365GraphClientFalso
        {
            MensajeIdsADevolver = ["graph-msg-1"],
            ErrorLecturaMensaje = Error.Crear("Integraciones.Microsoft365.ErrorApi", "429"),
        };
        var credencialRepositorio = new CredencialIntegracionRepositorioFalso();
        credencialRepositorio.Agregar(new CredencialIntegracion(conexion.Id, "refresh-token"));
        var servicio = CrearServicio(conexionRepositorio, conversacionRepositorio, graphClient, credencialRepositorio);
        var evento = new EventoWebhook(conexion.Id, "{\"value\":[{}]}");

        await servicio.ProcesarAsync(evento, CancellationToken.None);

        evento.Estado.Should().Be(EstadoEventoWebhook.Completado, "el Id ya ingerido se descarta antes de pedirlo");
        evento.ErrorProcesado.Should().BeNull();
        conversacionExistente.Mensajes.Should().ContainSingle();
    }

    [Fact]
    public async Task No_ingiere_nada_si_la_conexion_esta_deshabilitada()
    {
        var conexion = ConexionHabilitada();
        conexion.Deshabilitar();
        var conexionRepositorio = new ConexionIntegracionRepositorioFalso();
        conexionRepositorio.Agregar(conexion);
        var conversacionRepositorio = new ConversacionRepositorioFalso();
        var graphClient = new Microsoft365GraphClientFalso { MensajeIdsADevolver = ["graph-msg-1"] };
        var servicio = CrearServicio(conexionRepositorio, conversacionRepositorio, graphClient);
        var evento = new EventoWebhook(conexion.Id, "{\"value\":[{}]}");

        await servicio.ProcesarAsync(evento, CancellationToken.None);

        evento.Estado.Should().Be(EstadoEventoWebhook.Completado);
        conversacionRepositorio.Conversaciones.Should().BeEmpty();
        conexion.HuecoPendienteDesdeUtc.Should().Be(
            evento.FechaRecepcionUtc - ConexionIntegracion.RetrasoMaximoNotificacion,
            "el correo de una notificación descartada por desconectar se pierde: disparador (a)");
    }

    /// <summary>
    /// Q: la verificación ya había caducado, el evento esperaba en la cola sin perderse (sin marca) y el usuario desconecta.
    /// El descarte posterior por Deshabilitada es la pérdida: marca en su recepción − 4 h.
    /// </summary>
    [Fact]
    public async Task Desconectar_con_la_verificacion_caducada_y_un_evento_en_espera_marca_al_descartarlo()
    {
        var conexion = new ConexionIntegracion("cae@operador.test", "Buzón CAE");
        conexion.FijarIdentidadBuzon("inbox-cae");
        conexion.MarcarIdentidadVerificada(DateTime.UtcNow - ConexionIntegracion.VentanaVerificacionIdentidad - TimeSpan.FromHours(2));
        var conexiones = new ConexionIntegracionRepositorioFalso();
        conexiones.Agregar(conexion);
        var conversaciones = new ConversacionRepositorioFalso();
        var graph = new Microsoft365GraphClientFalso { MensajeIdsADevolver = ["m-1"] };
        var servicio = CrearServicio(conexiones, conversaciones, graph);
        var evento = new EventoWebhook(conexion.Id, "{}");

        await servicio.ProcesarAsync(evento, CancellationToken.None);
        evento.Estado.Should().Be(EstadoEventoWebhook.Pendiente, "sin verificar, espera");
        conexion.HuecoPendienteDesdeUtc.Should().BeNull("la caducidad sola no es pérdida");

        conexion.Deshabilitar();
        await servicio.ProcesarAsync(evento, CancellationToken.None);

        evento.Estado.Should().Be(EstadoEventoWebhook.Completado);
        conversaciones.Conversaciones.Should().BeEmpty();
        conexion.HuecoPendienteDesdeUtc.Should().Be(evento.FechaRecepcionUtc - ConexionIntegracion.RetrasoMaximoNotificacion);
    }

    /// <summary>El evento agota sus intentos y pasa a DescartadoDefinitivo: su correo no se leerá y marca (disparador a).</summary>
    [Fact]
    public async Task Un_evento_que_pasa_a_DescartadoDefinitivo_marca_el_hueco()
    {
        var conexion = ConexionHabilitada();
        var conexiones = new ConexionIntegracionRepositorioFalso();
        conexiones.Agregar(conexion);
        var graph = new Microsoft365GraphClientFalso
        {
            MensajeIdsADevolver = ["m-1"],
            ErrorLecturaMensaje = Error.Crear(CodigosErrorMicrosoft365.Transitorio, "503")
        };
        var credenciales = new CredencialIntegracionRepositorioFalso();
        credenciales.Agregar(new CredencialIntegracion(conexion.Id, "refresh"));
        var evento = new EventoWebhook(conexion.Id, "{}");
        for (var i = 1; i < EventoWebhook.MaximoIntentos; i++)
            evento.RegistrarFallo("fallo anterior");

        await CrearServicio(conexiones, new ConversacionRepositorioFalso(), graph, credenciales).ProcesarAsync(evento, CancellationToken.None);

        evento.Estado.Should().Be(EstadoEventoWebhook.DescartadoDefinitivo);
        conexion.HuecoPendienteDesdeUtc.Should().Be(evento.FechaRecepcionUtc - ConexionIntegracion.RetrasoMaximoNotificacion);
    }

    /// <summary>
    /// R: un 404 que no dice que falta el mensaje puede ser del buzón. No da el evento por resuelto ni gasta intentos: espera
    /// a que la verificación de la identidad decida. Tampoco marca: aún no se ha perdido nada.
    /// </summary>
    [Fact]
    public async Task Un_404_que_puede_ser_del_buzon_deja_el_evento_en_espera_sin_gastar_intentos()
    {
        var conexion = ConexionHabilitada();
        var conexiones = new ConexionIntegracionRepositorioFalso();
        conexiones.Agregar(conexion);
        var conversaciones = new ConversacionRepositorioFalso();
        var graph = new Microsoft365GraphClientFalso
        {
            MensajeIdsADevolver = ["m-1"],
            ErrorLecturaMensaje = Error.Crear(CodigosErrorMicrosoft365.BuzonNoEncontrado, "404")
        };
        var credenciales = new CredencialIntegracionRepositorioFalso();
        credenciales.Agregar(new CredencialIntegracion(conexion.Id, "refresh"));
        var evento = new EventoWebhook(conexion.Id, "{}");

        await CrearServicio(conexiones, conversaciones, graph, credenciales).ProcesarAsync(evento, CancellationToken.None);

        evento.Estado.Should().Be(EstadoEventoWebhook.Pendiente);
        evento.Intentos.Should().Be(0);
        evento.ErrorProcesado.Should().Be(IngestaWebhookService.MotivoEsperaBuzonNoEncontrado);
        conversaciones.Conversaciones.Should().BeEmpty();
        conexion.HuecoPendienteDesdeUtc.Should().BeNull();
    }

    /// <summary>
    /// Ronda 10: un 200 de Graph sin un campo obligatorio no se ingiere con datos inventados, no gasta intento y no da el
    /// evento por procesado: espera como el 404 que puede ser del buzón, con su propio motivo.
    /// </summary>
    [Fact]
    public async Task Un_mensaje_incompleto_deja_el_evento_en_espera_sin_gastar_intento_ni_marcarlo_procesado()
    {
        var conexion = ConexionHabilitada();
        var conexiones = new ConexionIntegracionRepositorioFalso();
        conexiones.Agregar(conexion);
        var conversaciones = new ConversacionRepositorioFalso();
        var graph = new Microsoft365GraphClientFalso
        {
            MensajeIdsADevolver = ["m-1"],
            ErrorLecturaMensaje = Error.Crear(CodigosErrorMicrosoft365.MensajeIncompleto, "sin remitente")
        };
        var credenciales = new CredencialIntegracionRepositorioFalso();
        credenciales.Agregar(new CredencialIntegracion(conexion.Id, "refresh"));
        var evento = new EventoWebhook(conexion.Id, "{}");
        var servicio = CrearServicio(conexiones, conversaciones, graph, credenciales);

        for (var i = 0; i < EventoWebhook.MaximoIntentos + 1; i++)
        {
            evento.MarcarEnProceso();
            await servicio.ProcesarAsync(evento, CancellationToken.None);
        }

        evento.Estado.Should().Be(EstadoEventoWebhook.Pendiente, "ni Completado ni descartado tras más pasadas que intentos");
        evento.Intentos.Should().Be(0);
        evento.ErrorProcesado.Should().Be(IngestaWebhookService.MotivoEsperaMensajeIncompleto);
        evento.SiguienteIntentoEnUtc.Should().BeAfter(DateTime.UtcNow.AddMinutes(10),
            "vuelve a la cola de la ingesta tras IntervaloEsperaVerificacion, como el de BuzonNoEncontrado");
        conversaciones.Conversaciones.Should().BeEmpty();
        conexion.HuecoPendienteDesdeUtc.Should().BeNull("aún no se ha perdido nada");
    }

    /// <summary>
    /// Tarea 4 de la ronda 10: el evento que espera por mensaje incompleto se reanuda igual que el de BuzonNoEncontrado,
    /// porque los dos pasan por el mismo <see cref="EventoWebhook.EsperarVerificacion"/>: misma cola (Pendiente con
    /// SiguienteIntentoEnUtc) y, cuando Graph ya devuelve el mensaje completo, se ingiere y queda Completado.
    /// </summary>
    [Theory]
    [InlineData(CodigosErrorMicrosoft365.MensajeIncompleto, IngestaWebhookService.MotivoEsperaMensajeIncompleto)]
    [InlineData(CodigosErrorMicrosoft365.BuzonNoEncontrado, IngestaWebhookService.MotivoEsperaBuzonNoEncontrado)]
    public async Task La_espera_por_mensaje_incompleto_se_reanuda_igual_que_la_de_buzon_no_encontrado(string codigo, string motivo)
    {
        var conexion = ConexionHabilitada();
        var conexiones = new ConexionIntegracionRepositorioFalso();
        conexiones.Agregar(conexion);
        var conversaciones = new ConversacionRepositorioFalso();
        var graph = new Microsoft365GraphClientFalso
        {
            MensajeIdsADevolver = ["m-1"],
            ErrorLecturaMensaje = Error.Crear(codigo, "transitorio"),
            MensajeADevolver = new MensajeGraphDto("m-1", "hilo", "Asunto", "contacto@ejemplo.test", "Texto", DateTime.UtcNow, [], []),
        };
        var credenciales = new CredencialIntegracionRepositorioFalso();
        credenciales.Agregar(new CredencialIntegracion(conexion.Id, "refresh"));
        var evento = new EventoWebhook(conexion.Id, "{}");
        var servicio = CrearServicio(conexiones, conversaciones, graph, credenciales);

        evento.MarcarEnProceso();
        var antes = DateTime.UtcNow;
        await servicio.ProcesarAsync(evento, CancellationToken.None);

        evento.Estado.Should().Be(EstadoEventoWebhook.Pendiente);
        evento.ErrorProcesado.Should().Be(motivo);
        evento.SiguienteIntentoEnUtc.Should().BeOnOrAfter(antes + EventoWebhook.IntervaloEsperaVerificacion);

        graph.ErrorLecturaMensaje = null;
        evento.MarcarEnProceso();
        await servicio.ProcesarAsync(evento, CancellationToken.None);

        evento.Estado.Should().Be(EstadoEventoWebhook.Completado);
        evento.Intentos.Should().Be(0);
        conversaciones.Conversaciones.Should().ContainSingle();
    }

    /// <summary>
    /// Tarea 4 de la ronda 10, el tope: el motivo no cambia la regla de <see cref="EventoWebhook.EsperarVerificacion"/>.
    /// Pasadas <see cref="EventoWebhook.TopeEsperaVerificacion"/> desde la recepción, los dos quedan Retenido, nunca
    /// descartados, y sin siguiente intento.
    /// </summary>
    [Theory]
    [InlineData(IngestaWebhookService.MotivoEsperaMensajeIncompleto)]
    [InlineData(IngestaWebhookService.MotivoEsperaBuzonNoEncontrado)]
    public void A_las_72_horas_la_espera_por_mensaje_incompleto_queda_retenida_como_la_de_buzon_no_encontrado(string motivo)
    {
        var evento = new EventoWebhook(Guid.NewGuid(), "{}");

        evento.EsperarVerificacion(motivo, evento.FechaRecepcionUtc + EventoWebhook.TopeEsperaVerificacion - TimeSpan.FromMinutes(1));
        evento.Estado.Should().Be(EstadoEventoWebhook.Pendiente);

        evento.EsperarVerificacion(motivo, evento.FechaRecepcionUtc + EventoWebhook.TopeEsperaVerificacion);
        evento.Estado.Should().Be(EstadoEventoWebhook.Retenido);
        evento.SiguienteIntentoEnUtc.Should().BeNull();
        evento.Intentos.Should().Be(0);
        evento.ErrorProcesado.Should().Be(motivo);
    }

    /// <summary>
    /// Sesión nocturna 2026-09-02: hasta que N4 cablea <c>MarcarConError</c>
    /// desde la renovación de suscripción de Graph, este estado era
    /// inalcanzable en producción (solo lo ponía el seeder de demo) y el
    /// mismo descarte silencioso de <see cref="No_ingiere_nada_si_la_conexion_esta_deshabilitada"/>
    /// bastaba. Con esa llamada real, la notificación descartada aquí puede
    /// ser una de verdad — el comportamiento no cambia (sigue sin ingerir
    /// nada ni reintentar), pero queda registrado con un log en vez de
    /// desaparecer sin rastro.
    /// </summary>
    [Fact]
    public async Task No_ingiere_nada_si_la_conexion_esta_en_error()
    {
        var conexion = ConexionHabilitada();
        conexion.MarcarConError("fallo simulado de renovación");
        var conexionRepositorio = new ConexionIntegracionRepositorioFalso();
        conexionRepositorio.Agregar(conexion);
        var conversacionRepositorio = new ConversacionRepositorioFalso();
        var graphClient = new Microsoft365GraphClientFalso { MensajeIdsADevolver = ["graph-msg-1"] };
        var servicio = CrearServicio(conexionRepositorio, conversacionRepositorio, graphClient);
        var evento = new EventoWebhook(conexion.Id, "{\"value\":[{}]}");

        await servicio.ProcesarAsync(evento, CancellationToken.None);

        evento.Estado.Should().Be(EstadoEventoWebhook.Completado);
        evento.ErrorProcesado.Should().BeNull("es un descarte de negocio, no un fallo transitorio que deba reintentarse");
        conversacionRepositorio.Conversaciones.Should().BeEmpty();
    }

    [Theory]
    [InlineData("mx; dmarc=pass header.from=dokify.net", true)]
    [InlineData("mx; dmarc=fail header.from=dokify.net; spf=pass smtp.mailfrom=dokify.net", false)]
    [InlineData(null, false)]
    [InlineData("mx; spf=pass smtp.mailfrom=avisos@dokify.net", true)]
    [InlineData("mx; spf=pass smtp.mailfrom=atacante.test", false)]
    [InlineData("mx; dkim=pass header.d=dokify.net", true)]
    [InlineData("mx; dkim=pass header.d=atacante.test", false)]
    [InlineData("mx; dmarc=pass header.from=atacante.test", false)]
    [InlineData("mx; dmarc=temperror header.from=dokify.net; dkim=pass header.d=dokify.net", false)]
    [InlineData("mx; dmarc=pass header.from=dokify.net; dmarc=fail header.from=dokify.net", false)]
    // Formato real de Microsoft 365, sin authserv-id.
    [InlineData("spf=pass (sender IP is 192.0.2.10) smtp.mailfrom=dokify.net; dkim=pass (signature was verified) header.d=dokify.net;dmarc=pass action=none header.from=dokify.net;compauth=pass reason=100", true)]
    [InlineData("spf=fail (sender IP is 192.0.2.66) smtp.mailfrom=atacante.test; dkim=none (message not signed) header.d=none;dmarc=fail action=none header.from=dokify.net;compauth=fail reason=000", false)]
    // Sin política DMARC publicada: decide SPF alineado o DKIM del propio dominio.
    [InlineData("mx; dmarc=none action=none header.from=dokify.net; dkim=pass header.d=dokify.net", true)]
    [InlineData("mx; dmarc=bestguesspass action=none header.from=dokify.net; spf=pass smtp.mailfrom=dokify.net", true)]
    [InlineData("mx; dmarc=none action=none header.from=dokify.net; spf=pass smtp.mailfrom=atacante.test", false)]
    // Una segunda cabecera puesta por el remitente junto a la del receptor anula la confianza.
    [InlineData("spf=fail smtp.mailfrom=atacante.test;dmarc=fail header.from=dokify.net||mx; dmarc=pass header.from=dokify.net", false)]
    [InlineData("mx; dmarc=pass header.from=dokify.net||spf=fail smtp.mailfrom=atacante.test;dmarc=fail header.from=dokify.net", false)]
    // Mayúsculas, error permanente, valor repetido y subdominio con igualdad estricta.
    [InlineData("mx; DMARC=PASS header.from=DOKIFY.NET", true)]
    [InlineData("mx; dmarc=permerror header.from=dokify.net; spf=pass smtp.mailfrom=dokify.net", false)]
    [InlineData("mx; dmarc=pass header.from=dokify.net header.from=atacante.test", false)]
    [InlineData("mx; dmarc=none header.from=dokify.net; spf=pass smtp.mailfrom=bounce.dokify.net; dkim=pass header.d=sub.dokify.net", false)]
    // Texto del remitente entrecomillado que inyectaría un segmento SPF.
    [InlineData("mx; dmarc=none header.from=dokify.net; spf=softfail smtp.mailfrom=\"x;spf=pass smtp.mailfrom=dokify.net;y=\"@atacante.test", false)]
    // Exchange marca el mensaje como no llegado por Internet: su cabecera de resultados no es de fiar.
    [InlineData("mx; dmarc=pass header.from=dokify.net||X-MS-Exchange-Organization-AuthAs: Internal", false)]
    [InlineData("mx; dmarc=pass header.from=dokify.net||X-MS-Exchange-Organization-AuthAs: Anonymous", true)]
    public async Task Una_plataforma_solo_es_de_confianza_con_autenticacion_alineada(string? autenticacion, bool confiable)
    {
        var conexion = new ConexionIntegracion("persona@empresa.test", "Personal", gestorPropietarioId: Guid.NewGuid()).Verificada();
        var conexionRepositorio = new ConexionIntegracionRepositorioFalso();
        conexionRepositorio.Agregar(conexion);
        var conversacionRepositorio = new ConversacionRepositorioFalso();
        var cerrada = new Conversacion("Hilo cerrado");
        cerrada.AsociarConexion(conexion.Id, "graph-thread-1");
        cerrada.CambiarEstado(EstadoConversacion.Cerrada, DateTime.UtcNow.AddDays(-1));
        conversacionRepositorio.Agregar(cerrada);
        List<CabeceraCorreoDto> cabeceras = [new("Auto-Submitted", "auto-replied")];
        // «||» separa cabeceras; las que empiezan por «X-» llevan su propio nombre antes de «: ».
        foreach (var valor in autenticacion?.Split("||") ?? [])
            cabeceras.Add(valor.StartsWith("X-", StringComparison.Ordinal)
                ? new(valor[..valor.IndexOf(": ", StringComparison.Ordinal)], valor[(valor.IndexOf(": ", StringComparison.Ordinal) + 2)..])
                : new("Authentication-Results", valor));
        var graphClient = new Microsoft365GraphClientFalso
        {
            MensajeIdsADevolver = ["graph-msg-1"],
            MensajeADevolver = new MensajeGraphDto(
                "graph-msg-1", "graph-thread-1", "Aviso pendiente", "noreply@dokify.net", "<p>Aviso</p>", DateTime.UtcNow, [], [], cabeceras),
        };
        var credencialRepositorio = new CredencialIntegracionRepositorioFalso();
        credencialRepositorio.Agregar(new CredencialIntegracion(conexion.Id, "refresh-token"));
        var proveedorId = Guid.NewGuid();
        var resolucionPlataforma = new ResolucionProveedorPlataformaCaeServiceFalso();
        resolucionPlataforma.RegistrarPlataformaPorDominioCorreo(new ProveedorPlataformaCaeCandidatoDto(proveedorId, "Dokify", true));
        var clasificacionRepositorio = new ClasificacionRuidoMensajeRepositorioFalso();
        var servicio = CrearServicio(
            conexionRepositorio, conversacionRepositorio, graphClient, credencialRepositorio,
            resolucionPlataforma, clasificacionRepositorio);
        var evento = new EventoWebhook(conexion.Id, "{\"value\":[{}]}");

        await servicio.ProcesarAsync(evento, CancellationToken.None);

        var clasificacion = clasificacionRepositorio.Clasificaciones.Should().ContainSingle().Subject;
        evento.Estado.Should().Be(EstadoEventoWebhook.Completado);
        clasificacion.EsNotificacionAutomatica.Should().Be(confiable);
        clasificacion.ProveedorPlataformaCaeId.Should().Be(confiable ? proveedorId : null);
        cerrada.Estado.Should().Be(EstadoConversacion.Cerrada);
        if (confiable)
        {
            cerrada.Mensajes.Should().ContainSingle();
            conversacionRepositorio.Conversaciones.Should().ContainSingle();
        }
        else
        {
            clasificacion.Motivo.Should().Be(MotivoRuidoMensaje.PosiblePhishing);
            cerrada.Mensajes.Should().BeEmpty();
            var continuacion = conversacionRepositorio.Conversaciones.Should().HaveCount(2).And.Subject.Single(c => c.Id != cerrada.Id);
            continuacion.ConversacionAnteriorId.Should().Be(cerrada.Id);
            continuacion.Mensajes.Should().ContainSingle();
        }
    }

    [Fact]
    public async Task Un_correo_de_remitente_desconocido_no_se_marca_como_notificacion_automatica()
    {
        var conexion = ConexionHabilitada();
        var conexionRepositorio = new ConexionIntegracionRepositorioFalso();
        conexionRepositorio.Agregar(conexion);
        var conversacionRepositorio = new ConversacionRepositorioFalso();
        var graphClient = new Microsoft365GraphClientFalso
        {
            MensajeIdsADevolver = ["graph-msg-1"],
            MensajeADevolver = new MensajeGraphDto(
                "graph-msg-1", "graph-thread-1", "Duda sobre CAE", "cliente@ejemplo.com", "<p>hola</p>", DateTime.UtcNow, [], []),
        };
        var credencialRepositorio = new CredencialIntegracionRepositorioFalso();
        credencialRepositorio.Agregar(new CredencialIntegracion(conexion.Id, "refresh-token"));
        var clasificacionRepositorio = new ClasificacionRuidoMensajeRepositorioFalso();
        var servicio = CrearServicio(
            conexionRepositorio, conversacionRepositorio, graphClient, credencialRepositorio,
            clasificacionRuidoRepositorio: clasificacionRepositorio);
        var evento = new EventoWebhook(conexion.Id, "{\"value\":[{}]}");

        await servicio.ProcesarAsync(evento, CancellationToken.None);

        var clasificacion = clasificacionRepositorio.Clasificaciones.Should().ContainSingle().Subject;
        clasificacion.EsNotificacionAutomatica.Should().BeFalse();
        clasificacion.ProveedorPlataformaCaeId.Should().BeNull();
    }

    [Fact]
    public async Task Registra_en_ArchivosGuardados_el_adjunto_descargado_para_poder_compensarlo_si_falla_el_guardado()
    {
        var conexion = ConexionHabilitada();
        var conexionRepositorio = new ConexionIntegracionRepositorioFalso();
        conexionRepositorio.Agregar(conexion);
        var conversacionRepositorio = new ConversacionRepositorioFalso();
        var graphClient = new Microsoft365GraphClientFalso
        {
            MensajeIdsADevolver = ["graph-msg-1"],
            MensajeADevolver = new MensajeGraphDto(
                "graph-msg-1", "graph-thread-1", "Duda sobre CAE", "cliente@ejemplo.com", "<p>hola</p>", DateTime.UtcNow,
                [], [new AdjuntoGraphDto("adjunto-1", "informe.pdf", "application/pdf", 1024)]),
            ContenidoAdjuntoADevolver = [1, 2, 3],
        };
        var credencialRepositorio = new CredencialIntegracionRepositorioFalso();
        credencialRepositorio.Agregar(new CredencialIntegracion(conexion.Id, "refresh-token"));
        var servicio = CrearServicio(conexionRepositorio, conversacionRepositorio, graphClient, credencialRepositorio);
        var evento = new EventoWebhook(conexion.Id, "{\"value\":[{}]}");

        await servicio.ProcesarAsync(evento, CancellationToken.None);

        servicio.ArchivosGuardados.Should().ContainSingle().Which.Should().EndWith("informe.pdf");
        var conversacion = conversacionRepositorio.Conversaciones.Should().ContainSingle().Subject;
        var mensaje = conversacion.Mensajes.Should().ContainSingle().Subject;
        mensaje.Adjuntos.Should().ContainSingle(a => a.ArchivoUrl == servicio.ArchivosGuardados[0])
            .Which.FechaIngestaUtc.Should().BeCloseTo(DateTime.UtcNow, TimeSpan.FromMinutes(1), "la ventana de la lectura por Vega se mide con la hora de ingesta (DN-K)");
    }

    [Theory]
    [MemberData(nameof(NombresDeAdjuntoRecibidos.Casos), MemberType = typeof(NombresDeAdjuntoRecibidos))]
    public async Task Un_adjunto_de_nombre_que_no_se_puede_guardar_se_conserva_con_el_nombre_normalizado(string recibido, string esperado)
    {
        var conexion = ConexionHabilitada();
        var conexionRepositorio = new ConexionIntegracionRepositorioFalso();
        conexionRepositorio.Agregar(conexion);
        var conversacionRepositorio = new ConversacionRepositorioFalso();
        var graphClient = new Microsoft365GraphClientFalso
        {
            MensajeIdsADevolver = ["graph-msg-1"],
            MensajeADevolver = new MensajeGraphDto(
                "graph-msg-1", "graph-thread-1", "Duda sobre CAE", "cliente@ejemplo.com", "<p>hola</p>", DateTime.UtcNow,
                [], [
                    new AdjuntoGraphDto("adjunto-1", recibido, "application/pdf", 3),
                    new AdjuntoGraphDto("adjunto-2", "segundo.pdf", "application/pdf", 3),
                ]),
            ContenidoAdjuntoADevolver = [1, 2, 3],
        };
        var credencialRepositorio = new CredencialIntegracionRepositorioFalso();
        credencialRepositorio.Agregar(new CredencialIntegracion(conexion.Id, "refresh-token"));
        var servicio = CrearServicio(conexionRepositorio, conversacionRepositorio, graphClient, credencialRepositorio);
        var evento = new EventoWebhook(conexion.Id, "{\"value\":[{}]}");

        await servicio.ProcesarAsync(evento, CancellationToken.None);

        evento.Estado.Should().Be(EstadoEventoWebhook.Completado);
        var adjuntos = conversacionRepositorio.Conversaciones.Should().ContainSingle().Subject.Mensajes.Should().ContainSingle().Subject.Adjuntos;
        adjuntos.Select(a => a.NombreArchivo).Should().BeEquivalentTo([esperado, "segundo.pdf"], "el raro no arrastra al que va detrás");
        var largo = adjuntos.Single(a => a.NombreArchivo == esperado);
        largo.TipoContenido.Should().Be("application/pdf");
        largo.TamanoBytes.Should().Be(3);
        largo.FechaIngestaUtc.Should().NotBeNull();
        servicio.ArchivosGuardados.Should().HaveCount(2).And.Contain(largo.ArchivoUrl);
        largo.ArchivoUrl.Should().EndWith(esperado, "el almacén saca la extensión de su clave del mismo nombre normalizado");
    }

    /// <summary>Se marca en línea y el cuerpo lo cita: sin un tipo de imagen válido no se puede esconder como firma.</summary>
    [Theory]
    [MemberData(nameof(NombresDeAdjuntoRecibidos.TiposInvalidos), MemberType = typeof(NombresDeAdjuntoRecibidos))]
    public async Task Un_adjunto_con_un_tipo_de_contenido_que_no_se_puede_guardar_se_conserva_como_archivo_desconocido(string tipo)
    {
        var conexion = ConexionHabilitada();
        var conexionRepositorio = new ConexionIntegracionRepositorioFalso();
        conexionRepositorio.Agregar(conexion);
        var conversacionRepositorio = new ConversacionRepositorioFalso();
        var graphClient = new Microsoft365GraphClientFalso
        {
            MensajeIdsADevolver = ["graph-msg-1"],
            MensajeADevolver = new MensajeGraphDto(
                "graph-msg-1", "graph-thread-1", "Duda sobre CAE", "cliente@ejemplo.com", "<img src=\"cid:raro@1\">", DateTime.UtcNow,
                [], [
                    new AdjuntoGraphDto("adjunto-1", "raro.pdf", tipo, 3, IsInline: true, ContentId: "raro@1"),
                    new AdjuntoGraphDto("adjunto-2", "segundo.pdf", "application/pdf", 3),
                ]),
            ContenidoAdjuntoADevolver = [1, 2, 3],
        };
        var credencialRepositorio = new CredencialIntegracionRepositorioFalso();
        credencialRepositorio.Agregar(new CredencialIntegracion(conexion.Id, "refresh-token"));
        var servicio = CrearServicio(conexionRepositorio, conversacionRepositorio, graphClient, credencialRepositorio);
        var evento = new EventoWebhook(conexion.Id, "{\"value\":[{}]}");

        await servicio.ProcesarAsync(evento, CancellationToken.None);

        evento.Estado.Should().Be(EstadoEventoWebhook.Completado);
        var adjuntos = conversacionRepositorio.Conversaciones.Should().ContainSingle().Subject.Mensajes.Should().ContainSingle().Subject.Adjuntos;
        adjuntos.Should().HaveCount(2);
        var raro = adjuntos.Single(a => a.NombreArchivo == "raro.pdf");
        raro.TipoContenido.Should().Be("application/octet-stream");
        raro.IsInline.Should().BeFalse("con un tipo desconocido cuenta como adjunto");
        adjuntos.Single(a => a.NombreArchivo == "segundo.pdf").TipoContenido.Should().Be("application/pdf");
    }

    [Fact]
    public async Task Guarda_la_imagen_en_linea_como_adjunto_con_su_marca_y_el_adjuntado_sin_ella()
    {
        var conexion = ConexionHabilitada();
        var conexionRepositorio = new ConexionIntegracionRepositorioFalso();
        conexionRepositorio.Agregar(conexion);
        var conversacionRepositorio = new ConversacionRepositorioFalso();
        var graphClient = new Microsoft365GraphClientFalso
        {
            MensajeIdsADevolver = ["graph-msg-1"],
            MensajeADevolver = new MensajeGraphDto(
                "graph-msg-1", "graph-thread-1", "DNI", "cliente@ejemplo.com",
                "<p>Saludos</p><img src=\"cid:firma001@01D9\"><img src=\"cid:contrato@01D9\"><img src=\"cid:raro@01D9\">", DateTime.UtcNow,
                [], [
                    // El cuerpo cita su contentId (con ángulos y otras mayúsculas): es la firma, queda fuera del recuento.
                    new AdjuntoGraphDto("adjunto-1", "firma.png", "image/png", 512, IsInline: true, ContentId: "<FIRMA001@01d9>"),
                    new AdjuntoGraphDto("adjunto-2", "informe.pdf", "application/pdf", 1024),
                    // Graph también marca en línea un PDF real (correo en RTF, disposición inline): la ingesta lo guarda sin marca,
                    // aunque el cuerpo cite su contentId.
                    new AdjuntoGraphDto("adjunto-3", "contrato.pdf", "application/pdf", 2048, IsInline: true, ContentId: "contrato@01D9"),
                    // Foto del iPhone: Graph la da en línea, pero el cuerpo no la cita. Cuenta como adjunto.
                    new AdjuntoGraphDto("adjunto-4", "IMG_0001.jpg", "image/jpeg", 4096, IsInline: true, ContentId: "foto-iphone@01D9"),
                    // Sin contentId no hay con qué buscarla en el cuerpo. Cuenta como adjunto.
                    new AdjuntoGraphDto("adjunto-5", "captura.png", "image/png", 256, IsInline: true, ContentId: null),
                    // Solo parece una imagen al quitarle lo que lleva delante: puede ser cualquier cosa. Cuenta como adjunto.
                    new AdjuntoGraphDto("adjunto-6", "raro.pdf", "\r\nimage/png", 256, IsInline: true, ContentId: "raro@01D9"),
                ]),
            ContenidoAdjuntoADevolver = [1, 2, 3],
        };
        var credencialRepositorio = new CredencialIntegracionRepositorioFalso();
        credencialRepositorio.Agregar(new CredencialIntegracion(conexion.Id, "refresh-token"));
        var servicio = CrearServicio(conexionRepositorio, conversacionRepositorio, graphClient, credencialRepositorio);

        await servicio.ProcesarAsync(new EventoWebhook(conexion.Id, "{\"value\":[{}]}"), CancellationToken.None);

        // Los seis se guardan: el filtro es de la lista y del reparto, no de la ingesta (un DNI pegado se reparte y Vega lo lee a demanda).
        var adjuntos = conversacionRepositorio.Conversaciones.Should().ContainSingle().Subject.Mensajes.Should().ContainSingle().Subject.Adjuntos;
        adjuntos.Should().HaveCount(6);
        adjuntos.Single(a => a.NombreArchivo == "raro.pdf").IsInline.Should().BeFalse("se decide con el tipo tal como llegó, no con el que se guarda");
        adjuntos.Single(a => a.NombreArchivo == "firma.png").IsInline.Should().BeTrue("la firma con isInline, imagen y cid citado en el cuerpo queda fuera del recuento");
        adjuntos.Single(a => a.NombreArchivo == "informe.pdf").IsInline.Should().BeFalse();
        adjuntos.Single(a => a.NombreArchivo == "contrato.pdf").IsInline.Should().BeFalse("solo una imagen marcada en línea queda fuera; un PDF marcado cuenta como adjunto");
        adjuntos.Single(a => a.NombreArchivo == "IMG_0001.jpg").IsInline.Should().BeFalse("una foto en línea que el cuerpo no cita cuenta como adjunto");
        adjuntos.Single(a => a.NombreArchivo == "captura.png").IsInline.Should().BeFalse("sin contentId el adjunto cuenta");
    }

    private const string CuerpoConFirma = "<p>Saludos</p><img src=\"cid:firma001@01D9\" alt=\"firma\">";

    [Theory]
    // Las tres condiciones a la vez.
    [InlineData(true, "image/png", "firma001@01D9", CuerpoConFirma, true)]
    [InlineData(true, "IMAGE/JPEG", "firma001@01D9", CuerpoConFirma, true)]
    // El contentId se compara sin ángulos en el contentId y sin distinguir mayúsculas en ninguno de los dos lados.
    [InlineData(true, "image/png", "<firma001@01D9>", CuerpoConFirma, true)]
    [InlineData(true, "image/png", "FIRMA001@01d9", CuerpoConFirma, true)]
    [InlineData(true, "image/png", "<Firma001@01d9>", "<IMG SRC='CID:FIRMA001@01D9'>", true)]
    [InlineData(true, "image/png", "firma001@01D9", "<div style=\"background:url(cid:firma001@01D9)\"></div>", true)]
    [InlineData(true, "image/png", "firma001@01D9", "<img src=cid:firma001@01D9>", true)]
    [InlineData(true, "image/png", "firma001@01D9", "texto cid:firma001@01D9", true)]
    // Falta una de las tres condiciones.
    [InlineData(false, "image/png", "firma001@01D9", CuerpoConFirma, false)]
    [InlineData(true, "application/pdf", "firma001@01D9", CuerpoConFirma, false)]
    [InlineData(true, "image/png", "otra-imagen@01D9", CuerpoConFirma, false)]
    // contentId ausente o vacío, o cuerpo ausente o vacío: no es en línea.
    [InlineData(true, "image/png", null, CuerpoConFirma, false)]
    [InlineData(true, "image/png", "", CuerpoConFirma, false)]
    [InlineData(true, "image/png", "<>", CuerpoConFirma, false)]
    [InlineData(true, "image/png", "firma001@01D9", null, false)]
    [InlineData(true, "image/png", "firma001@01D9", "", false)]
    // La cita acaba donde acaba el identificador: un prefijo no cita al adjunto.
    [InlineData(true, "image/png", "firma001", CuerpoConFirma, false)]
    [InlineData(true, "image/png", "firma001@01D9", "<img src=\"cid:firma001@01D9-otra\">", false)]
    [InlineData(true, "image/png", "firma001@01D9", "<img src=\"cid:firma001@01D9-otra\"><img src=\"cid:firma001@01D9\">", true)]
    [InlineData(true, "image/png", "<>", "<img src=\"cid:\">", false)]
    [InlineData(true, "image/png", "", "<img src=\"cid:\"> cid: ", false)]
    [InlineData(true, "image/png", "logo", "<img src=\"cid:logo=v2\">", false)]
    [InlineData(true, "image/png", "logo", "<img src=\"cid:logo/v2\">", false)]
    [InlineData(true, "image/png", "logo", "<img src=\"cid:logo&quot;>", true)]
    // «cid:» ha de empezar una palabra: un sufijo de otro identificador (acid:, x-cid:) no es una cita, y la búsqueda sigue.
    [InlineData(true, "image/png", "logo", "<p>acid:logo</p>", false)]
    [InlineData(true, "image/png", "logo", "<p>x-cid:logo</p>", false)]
    [InlineData(true, "image/png", "logo", "<p>acid:logo</p><img src=\"cid:logo\">", true)]
    [InlineData(true, "image/png", "logo", "<p>1cid:logo</p>", false)]
    [InlineData(true, "image/png", "logo", "<p>_cid:logo</p>", false)]
    [InlineData(true, "image/png", "logo", "<p>a.cid:logo</p>", false)]
    [InlineData(true, "image/png", "logo", "<p>a:cid:logo</p>", false)]
    // Al principio del cuerpo no hay carácter previo y la cita cuenta.
    [InlineData(true, "image/png", "logo", "cid:logo", true)]
    // Sin el prefijo cid: el identificador suelto en el cuerpo no basta.
    [InlineData(true, "image/png", "firma001@01D9", "<p>firma001@01D9</p>", false)]
    public void Solo_una_imagen_marcada_en_linea_y_citada_por_el_cuerpo_es_imagen_en_linea(
        bool marcaGraph, string tipo, string? contentId, string? cuerpoHtml, bool esperado)
    {
        // Un PDF que Graph marca en línea (correo en RTF, disposición inline) es un archivo real, y una foto del iPhone llega
        // con isInline sin que el cuerpo la cite: las dos cuentan como adjuntos.
        IngestaWebhookService.EsImagenEnLinea(new AdjuntoGraphDto("a-1", "archivo", tipo, 10, marcaGraph, contentId), cuerpoHtml)
            .Should().Be(esperado);
    }

    [Fact]
    public async Task Registra_el_fallo_sin_marcar_procesado_si_falla_el_refresco_del_token()
    {
        var conexion = ConexionHabilitada();
        var conexionRepositorio = new ConexionIntegracionRepositorioFalso();
        conexionRepositorio.Agregar(conexion);
        var conversacionRepositorio = new ConversacionRepositorioFalso();
        var graphClient = new Microsoft365GraphClientFalso { MensajeIdsADevolver = ["graph-msg-1"], FallaRefresco = true };
        var credencialRepositorio = new CredencialIntegracionRepositorioFalso();
        credencialRepositorio.Agregar(new CredencialIntegracion(conexion.Id, "refresh-token"));
        var registro = new RegistroQueCapturaTodo<IngestaWebhookService>();
        var servicio = CrearServicio(conexionRepositorio, conversacionRepositorio, graphClient, credencialRepositorio, logger: registro);
        var evento = new EventoWebhook(conexion.Id, "{\"value\":[{}]}");

        await servicio.ProcesarAsync(evento, CancellationToken.None);

        registro.DebeEstarLimpioDeDatosPersonales("fallo simulado");
        var aviso = registro.Entradas.Should().ContainSingle(e =>
            e.Nivel == LogLevel.Warning && e.Contenido.Contains("MensajeId=graph-msg-1")).Which;
        aviso.Contenido.Should().Contain("CodigoError=Integraciones.Microsoft365.ErrorAutenticacion");
        evento.Estado.Should().Be(EstadoEventoWebhook.Pendiente);
        evento.Intentos.Should().Be(1);
        evento.ErrorProcesado.Should().Be("No se pudo procesar el evento de webhook de Microsoft 365.");
    }

    [Fact]
    public void ClasificarCorreoBuzonPersonal_marca_correo_interno_cuando_comparte_dominio_con_el_buzon()
    {
        IngestaWebhookService.ClasificarCorreoBuzonPersonal("rrhh@arcosspa.com", "gestor@arcosspa.com")
            .Should().Be(MotivoRuidoMensaje.CorreoInterno);
    }

    [Fact]
    public void ClasificarCorreoBuzonPersonal_marca_correo_interno_para_un_subdominio_propio()
    {
        IngestaWebhookService.ClasificarCorreoBuzonPersonal("notificaciones@mail.arcosspa.com", "gestor@arcosspa.com")
            .Should().Be(MotivoRuidoMensaje.CorreoInterno);
    }

    [Fact]
    public void ClasificarCorreoBuzonPersonal_marca_posible_phishing_para_un_dominio_ajeno()
    {
        IngestaWebhookService.ClasificarCorreoBuzonPersonal("alguien@dominio-desconocido.com", "gestor@arcosspa.com")
            .Should().Be(MotivoRuidoMensaje.PosiblePhishing);
    }

    [Fact]
    public void ClasificarCorreoBuzonPersonal_marca_posible_phishing_si_el_remitente_no_tiene_forma_de_email()
    {
        IngestaWebhookService.ClasificarCorreoBuzonPersonal("no-es-un-email", "gestor@arcosspa.com")
            .Should().Be(MotivoRuidoMensaje.PosiblePhishing);
    }
}
