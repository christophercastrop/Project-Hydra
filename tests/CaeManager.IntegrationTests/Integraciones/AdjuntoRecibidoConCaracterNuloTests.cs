using System.Reflection;
using CaeManager.Application.Common;
using CaeManager.Application.Comunicaciones;
using CaeManager.Application.Comunicaciones.Deteccion;
using CaeManager.Application.Integraciones;
using CaeManager.Domain.Common;
using CaeManager.Domain.Comunicaciones;
using CaeManager.Domain.Empresas;
using CaeManager.Domain.Integraciones;
using CaeManager.Infrastructure.Integraciones;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using CaeManager.Infrastructure.Persistence.Repositories;
using FluentAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;
using Xunit;

namespace CaeManager.IntegrationTests.Integraciones;

/// <summary>
/// El carácter nulo (U+0000) en los metadatos de un adjunto entrante, con las dos ingestas y PostgreSQL reales. Los dobles
/// en memoria lo guardan sin queja; PostgreSQL rechaza el guardado entero, y con él el mensaje.
/// </summary>
public class AdjuntoRecibidoConCaracterNuloTests : IAsyncLifetime
{
    private const string Telefono = "+34600000000";

    private readonly string _cadenaConexion = BaseDatosPostgresDePruebas.CadenaConexionUnica();
    private readonly Guid _tenant = Guid.NewGuid();
    private readonly IDataProtectionProvider _proteccion = new EphemeralDataProtectionProvider();

    public async Task InitializeAsync()
    {
        await using var contexto = CrearContexto();
        await contexto.Database.MigrateAsync();
    }

    public async Task DisposeAsync() => await BaseDatosPostgresDePruebas.EliminarAsync(_cadenaConexion);

    /// <summary>Control del instrumento: si PostgreSQL lo admitiese, las otras pruebas no demostrarían nada.</summary>
    [Theory]
    [InlineData("infor\0me.pdf", "application/pdf", "Hola")]
    [InlineData("informe.pdf", "application/\0pdf", "Hola")]
    [InlineData("informe.pdf", "application/pdf", "Ho\0la")]
    public async Task PostgreSQL_rechaza_el_mensaje_entero_si_llega_sin_normalizar(string nombre, string tipo, string cuerpo)
    {
        await using var contexto = CrearContexto();
        var conversacion = Conversacion.CrearWhatsApp(Telefono, Guid.NewGuid(), null, null);
        conversacion.AgregarMensaje(DireccionMensaje.Entrante, CanalConversacion.WhatsApp, Telefono, cuerpo, mensajeExternoId: "wamid.control")
            .AgregarAdjunto(nombre, tipo, 3, "clave-control");
        contexto.Conversaciones.Add(conversacion);

        (await FluentActions.Awaiting(() => contexto.SaveChangesAsync()).Should().ThrowAsync<DbUpdateException>())
            .WithInnerException<PostgresException>().Which.SqlState.Should().Be("22021", "es la secuencia no válida para UTF-8, no otro fallo");
    }

    [Fact]
    public async Task Un_correo_con_el_caracter_nulo_en_el_nombre_y_en_el_tipo_de_un_adjunto_se_guarda_con_todos_sus_adjuntos()
    {
        var mensaje = await IngerirCorreoAsync(Task.FromResult(Result.Exito(new MensajeGraphDto(
            "graph-1", "hilo-1", "Documentación", "contacto@ejemplo.es", "<p>Adjunto</p>", DateTime.UtcNow, [],
            [
                new AdjuntoGraphDto("adjunto-1", "infor\0me.pdf", "application/\0pdf", 3),
                new AdjuntoGraphDto("adjunto-2", "segundo.pdf", "application/pdf", 3),
            ]))));
        mensaje.Adjuntos.Select(a => (a.NombreArchivo, a.TipoContenido)).Should().BeEquivalentTo(
            new[] { ("infor_me.pdf", "application/octet-stream"), ("segundo.pdf", "application/pdf") });
    }

    [Fact]
    public async Task Una_primera_pagina_estable_y_su_continuacion_se_guardan_en_un_solo_mensaje()
    {
        var transporte = new AdjuntosPaginados();
        using var http = new HttpClient(transporte);
        var graph = new Microsoft365GraphClient(http, Options.Create(new Microsoft365GraphOptions()),
            NullLogger<Microsoft365GraphClient>.Instance);
        var mensaje = await IngerirCorreoAsync(graph.ObtenerMensajeAsync(
            "token", new BuzonGraph("cae@ejemplo.es", false), "graph-1", CancellationToken.None));

        transporte.Lecturas.Should().Be(2);
        mensaje.Adjuntos.Select(a => a.NombreArchivo).Should().BeEquivalentTo(new[] { "primero.pdf", "segundo.pdf" });

        await using var contexto = CrearContexto();
        var remitente = await contexto.ParticipantesConversacion.SingleAsync(p => p.ConversacionId == mensaje.ConversacionId);
        remitente.Rol.Should().Be(RolParticipante.De);
        remitente.Email.Should().Be("contacto@ejemplo.es");
        remitente.TipoOrigen.Should().Be(TipoParticipanteOrigen.Desconocido);
    }

    private sealed class AdjuntosPaginados : HttpMessageHandler
    {
        public int Lecturas { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Lecturas++;
            var cuerpo = request.RequestUri!.AbsoluteUri == "https://graph.microsoft.com/v1.0/me/messages/graph-1/attachments?$skip=1"
                ? """
                  {"value":[{"id":"a","name":"primero.pdf"},{"id":"b","name":"segundo.pdf","contentType":"application/pdf","size":3}]}
                  """
                : """
                  {"from":{"emailAddress":{"address":"contacto@ejemplo.es"}},"receivedDateTime":"2026-11-09T10:00:00Z",
                   "conversationId":"hilo-1","subject":"Documentación","body":{"content":"Adjunto"},"hasAttachments":true,
                   "attachments":[{"id":"a","name":"primero.pdf","contentType":"application/pdf","size":3}],
                   "attachments@odata.nextLink":"https://graph.microsoft.com/v1.0/me/messages/graph-1/attachments?$skip=1"}
                  """;
            return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new StringContent(cuerpo) });
        }
    }

    private async Task<Mensaje> IngerirCorreoAsync(Task<Result<MensajeGraphDto>> lectura)
    {
        var buzon = new ConexionIntegracion("cae@ejemplo.es", "Buzón CAE");
        buzon.FijarIdentidadBuzon("identidad-cae");
        buzon.MarcarIdentidadVerificada(DateTime.UtcNow);
        var eventoId = await SembrarAsync(buzon.Id, buzon, new CredencialIntegracion(buzon.Id, "refresco-inicial"));
        var graph = Proveedor.De<IMicrosoft365GraphClient>(new()
        {
            [nameof(IMicrosoft365GraphClient.RefrescarTokensAsync)] =
                Task.FromResult(Result.Exito(new TokensGraphDto("token", "refresco-nuevo", DateTime.UtcNow.AddHours(1)))),
            [nameof(IMicrosoft365GraphClient.ExtraerMensajeIdsDeNotificacion)] = (IReadOnlyList<string>)["graph-1"],
            [nameof(IMicrosoft365GraphClient.ObtenerMensajeAsync)] = lectura,
            [nameof(IMicrosoft365GraphClient.ObtenerContenidoAdjuntoAsync)] = Task.FromResult(Result.Exito<byte[]>([1, 2, 3])),
        });

        await using (var contexto = CrearContexto())
        {
            var servicio = new IngestaWebhookService(
                new ConexionIntegracionRepository(contexto), new ConversacionRepository(contexto), graph,
                new AccesoGraphService(new CredencialIntegracionRepository(contexto), graph), new AlmacenQueSoloGuarda(),
                Proveedor.De<ISugerenciaVisitaCorreoService>(), Proveedor.De<ISugerenciaGestionCorreoService>(),
                new ResolucionParticipanteConversacionService(contexto, contexto, contexto),
                Proveedor.De<IResolucionProveedorPlataformaCaeService>(new()
                {
                    [nameof(IResolucionProveedorPlataformaCaeService.ResolverPorDominioCorreoAsync)] =
                        Task.FromResult<IReadOnlyList<ProveedorPlataformaCaeCandidatoDto>>([]),
                }),
                new ClasificacionRuidoMensajeRepository(contexto), Proveedor.De<IClasificacionRuidoMensajeService>(),
                Proveedor.De<IRelevanciaCaeService>(), DeteccionInactiva<IAlertaCriticaService>(),
                NullLogger<IngestaWebhookService>.Instance, DeteccionInactiva<IIntencionConversacionService>(),
                elegibilidadResponsable: null!);
            var evento = await contexto.EventosWebhook.SingleAsync(e => e.Id == eventoId);

            await servicio.ProcesarAsync(evento, CancellationToken.None);
            await contexto.SaveChangesAsync();
        }

        return await LeerMensajeAsync(eventoId);
    }

    [Theory]
    [InlineData(null, "[Documento: infor\uFFFDme.pdf]")]
    [InlineData("Ho\0la", "Ho\uFFFDla")]
    public async Task Un_documento_de_WhatsApp_con_el_caracter_nulo_se_guarda_con_su_mensaje(string? texto, string cuerpo)
    {
        var conexion = new ConexionIntegracion("+34600000001", "Línea", proveedor: ProveedorIntegracion.WhatsApp);
        var eventoId = await SembrarAsync(conexion.Id, conexion, new LineaWhatsApp(
            conexion.Id, "111222333", "waba-1", "+34600000001", "token", ModoAsignacionLinea.GestorFijo, Guid.NewGuid()));
        var meta = Proveedor.De<IWhatsAppCloudApiClient>(new()
        {
            [nameof(IWhatsAppCloudApiClient.ExtraerNotificacion)] = new NotificacionWhatsAppDto("111222333",
                [new("wamid.1", Telefono, "Contacto", "document", texto, "media-1", "infor\0me.pdf", "application/\0pdf", DateTime.UtcNow)], []),
            [nameof(IWhatsAppCloudApiClient.DescargarMediaAsync)] =
                Task.FromResult(Result.Exito(new MediaDescargadoWhatsAppDto([1, 2, 3], "application/pdf"))),
        });

        await using (var contexto = CrearContexto())
        {
            var servicio = new IngestaWebhookWhatsAppService(
                new ConexionIntegracionRepository(contexto), new LineaWhatsAppRepository(contexto), new ConversacionRepository(contexto),
                new ContactoWhatsAppRepository(contexto), Proveedor.De<IEmpresaRepository>(), meta, new AlmacenQueSoloGuarda(), contexto,
                DeteccionInactiva<IAlertaCriticaService>(), NullLogger<IngestaWebhookWhatsAppService>.Instance,
                DeteccionInactiva<IIntencionConversacionService>(), contexto, new EventoWebhookRepository(contexto),
                FijarResponsableBuzonBajoRlsTests.Elegibilidad(contexto, new TenantActualAmbiental { TenantId = _tenant }),
                FijarResponsableBuzonBajoRlsTests.Retenida(contexto, new TenantActualAmbiental { TenantId = _tenant }),
                new TransaccionDeComando(contexto));
            var evento = await contexto.EventosWebhook.SingleAsync(e => e.Id == eventoId);

            await servicio.ProcesarAsync(evento, CancellationToken.None);
            await contexto.SaveChangesAsync();
        }

        var mensaje = await LeerMensajeAsync(eventoId);
        mensaje.CuerpoHtml.Should().Be(cuerpo);
        var adjunto = mensaje.Adjuntos.Should().ContainSingle().Subject;
        adjunto.NombreArchivo.Should().Be("infor_me.pdf");
        adjunto.TipoContenido.Should().Be("application/pdf", "el tipo del mensaje no se puede guardar y el de la descarga sí");
    }

    private CaeManagerDbContext CrearContexto()
    {
        var tenantActual = new TenantActualAmbiental { TenantId = _tenant };
        var opciones = new DbContextOptionsBuilder<CaeManagerDbContext>()
            .UseNpgsql(_cadenaConexion, npgsql => npgsql.MigrationsAssembly("CaeManager.Migrations.PostgreSQL"))
            .AddInterceptors(new TenantSelladoInterceptor(tenantActual))
            .Options;

        return new CaeManagerDbContext(opciones, _proteccion, tenantActual);
    }

    /// <summary>Lo que necesita la conexión y un evento suyo, ya reclamado. Devuelve el Id del evento.</summary>
    private async Task<Guid> SembrarAsync(Guid conexionId, params object[] entidades)
    {
        await using var contexto = CrearContexto();
        var evento = new EventoWebhook(conexionId, "{}");
        evento.MarcarEnProceso();
        contexto.AddRange(entidades);
        contexto.Add(evento);
        await contexto.SaveChangesAsync();
        return evento.Id;
    }

    /// <summary>El único mensaje guardado, leído en un contexto nuevo, con su evento completado.</summary>
    private async Task<Mensaje> LeerMensajeAsync(Guid eventoId)
    {
        await using var contexto = CrearContexto();
        (await contexto.EventosWebhook.SingleAsync(e => e.Id == eventoId)).Estado.Should().Be(EstadoEventoWebhook.Completado);
        return await contexto.Mensajes.Include(m => m.Adjuntos).SingleAsync();
    }

    private static T DeteccionInactiva<T>() where T : class => Proveedor.De<T>(new() { ["ProcesarAsync"] = Task.CompletedTask });

    /// <summary>Responde a cada método con lo que se le da, y falla si se llama a otro.</summary>
    public class Proveedor : DispatchProxy
    {
        private Dictionary<string, object> _respuestas = [];

        public static T De<T>(Dictionary<string, object>? respuestas = null) where T : class
        {
            var doble = Create<T, Proveedor>();
            ((Proveedor)(object)doble)._respuestas = respuestas ?? [];
            return doble;
        }

        protected override object? Invoke(MethodInfo? metodo, object?[]? argumentos) =>
            _respuestas.TryGetValue(metodo!.Name, out var respuesta)
                ? respuesta
                : throw new NotSupportedException($"El doble no responde a {metodo.Name}.");
    }

    private sealed class AlmacenQueSoloGuarda : IFileStorageService
    {
        public Task<string> GuardarAsync(Stream contenido, string nombreArchivoOriginal, CancellationToken cancellationToken = default) =>
            Task.FromResult($"clave-{Guid.NewGuid():N}");

        public Task<Stream> AbrirAsync(string identificador, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task EliminarAsync(string identificador, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }
}
