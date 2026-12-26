using System.Reflection;
using CaeManager.Application.Common;
using CaeManager.Application.Comunicaciones;
using CaeManager.Application.Comunicaciones.Deteccion;
using CaeManager.Application.Integraciones;
using CaeManager.Domain.Common;
using CaeManager.Domain.Comunicaciones;
using CaeManager.Domain.Integraciones;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using CaeManager.Infrastructure.Persistence.Repositories;
using FluentAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace CaeManager.IntegrationTests.Integraciones;

/// <summary>Un evento de Microsoft 365 con varios correos, guardado de una vez con las restricciones reales de PostgreSQL.</summary>
public class IngestaDeVariosCorreosTests : IAsyncLifetime
{
    private readonly string _cadenaConexion = BaseDatosPostgresDePruebas.CadenaConexionUnica();
    private readonly Guid _tenant = Guid.NewGuid();
    private readonly IDataProtectionProvider _proteccion = new EphemeralDataProtectionProvider();

    public async Task InitializeAsync()
    {
        await using var contexto = CrearContexto();
        await contexto.Database.MigrateAsync();
    }

    public async Task DisposeAsync() => await BaseDatosPostgresDePruebas.EliminarAsync(_cadenaConexion);

    [Fact]
    public async Task Los_correos_de_un_hilo_nuevo_quedan_en_una_conversacion_y_el_evento_completado()
    {
        var (evento, ingesta) = await IngerirAsync(
            Correo("msg-1", "hilo-1"), Correo("msg-2", "hilo-1"), Correo("msg-1", "hilo-1"), Correo("msg-3", "hilo-2", "Ho\0la"));

        evento.Estado.Should().Be(EstadoEventoWebhook.Completado);
        ingesta.AcusesPendientes.Select(a => a.MensajeExternoId).Should().Equal("msg-1", "msg-3");
        (await CorreosPorHiloAsync()).Should().BeEquivalentTo(["hilo-1: msg-1 msg-2", "hilo-2: msg-3"]);
    }

    [Fact]
    public async Task Un_correo_que_no_se_puede_ingerir_no_impide_guardar_los_demas()
    {
        var (evento, _) = await IngerirAsync(
            Correo("msg-malo", "hilo-1") with { Remitente = new string('a', 320) + "@ejemplo.es" },
            Correo("msg-1", "hilo-1"), Correo("msg-2", "hilo-1"));

        evento.Estado.Should().Be(EstadoEventoWebhook.Pendiente);
        evento.Intentos.Should().Be(1);
        (await CorreosPorHiloAsync()).Should().Equal("hilo-1: msg-1 msg-2");
    }

    /// <summary>La alerta guarda el texto ya decodificado, que puede llevar lo que el cuerpo no llevaba.</summary>
    [Fact]
    public async Task Un_correo_con_alerta_critica_se_guarda_con_los_demas()
    {
        var (evento, _) = await IngerirAsync(Correo("msg-1", "hilo-1", "Denuncia &#0; adjunta"), Correo("msg-2", "hilo-2"));

        evento.Estado.Should().Be(EstadoEventoWebhook.Completado);
        (await CorreosPorHiloAsync()).Should().BeEquivalentTo(["hilo-1: msg-1", "hilo-2: msg-2"]);
        await using var contexto = CrearContexto();
        (await contexto.AlertasCriticasConversacion.SingleAsync()).TextoDisparador.Should().Be("Denuncia \uFFFD adjunta");
    }

    private static MensajeGraphDto Correo(string id, string hilo, string cuerpo = "Hola") => new(
        id, hilo, "Consulta", "contacto@ejemplo.es", cuerpo, DateTime.UtcNow, [], [],
        [new("Authentication-Results", "mx.ejemplo.es; dmarc=pass header.from=ejemplo.es")]);

    private async Task<List<string>> CorreosPorHiloAsync()
    {
        await using var contexto = CrearContexto();
        var hilos = await contexto.Conversaciones.Include(c => c.Mensajes).ToListAsync();
        return hilos.ConvertAll(h => $"{h.HiloExternoId}: {string.Join(' ', h.Mensajes.Select(m => m.MensajeExternoId).Order())}");
    }

    /// <summary>Como el servicio en segundo plano: un único guardado al final. Devuelve el evento tal como quedó guardado.</summary>
    private async Task<(EventoWebhook Evento, IngestaWebhookService Ingesta)> IngerirAsync(params MensajeGraphDto[] correos)
    {
        await using (var siembra = CrearContexto())
        {
            var buzon = new ConexionIntegracion("cae@ejemplo.es", "Buzón CAE");
            buzon.FijarIdentidadBuzon("identidad-cae");
            buzon.MarcarIdentidadVerificada(DateTime.UtcNow);
            buzon.FijarAcuseAutomatico(true);
            var nuevo = new EventoWebhook(buzon.Id, "{}");
            nuevo.MarcarEnProceso();
            siembra.AddRange(buzon, new CredencialIntegracion(buzon.Id, "refresco-inicial"), nuevo);
            await siembra.SaveChangesAsync();
        }

        var graph = Doble.De<IMicrosoft365GraphClient>((metodo, argumentos) => metodo switch
        {
            nameof(IMicrosoft365GraphClient.RefrescarTokensAsync) =>
                Task.FromResult(Result.Exito(new TokensGraphDto("token", "refresco-nuevo", DateTime.UtcNow.AddHours(1)))),
            nameof(IMicrosoft365GraphClient.ExtraerMensajeIdsDeNotificacion) => (IReadOnlyList<string>)[.. correos.Select(c => c.MensajeExternoId)],
            nameof(IMicrosoft365GraphClient.ObtenerMensajeAsync) =>
                Task.FromResult(Result.Exito(correos.First(c => c.MensajeExternoId == argumentos.OfType<string>().Last()))),
            _ => null
        });

        await using var contexto = CrearContexto();
        var servicio = new IngestaWebhookService(
            new ConexionIntegracionRepository(contexto), new ConversacionRepository(contexto), graph,
            new AccesoGraphService(new CredencialIntegracionRepository(contexto), graph), Doble.De<IFileStorageService>(),
            Doble.De<ISugerenciaVisitaCorreoService>(), Doble.De<ISugerenciaGestionCorreoService>(),
            Doble.De<IResolucionParticipanteConversacionService>(),
            Doble.De<IResolucionProveedorPlataformaCaeService>((_, _) => Task.FromResult<IReadOnlyList<ProveedorPlataformaCaeCandidatoDto>>([])),
            new ClasificacionRuidoMensajeRepository(contexto), Doble.De<IClasificacionRuidoMensajeService>(),
            Doble.De<IRelevanciaCaeService>(), Doble.De<IAlertaCriticaService>((_, argumentos) => Alertar(argumentos.OfType<Mensaje>().Single())),
            NullLogger<IngestaWebhookService>.Instance, Doble.De<IIntencionConversacionService>((_, _) => Task.CompletedTask),
            elegibilidadResponsable: null!,
            eventosConversacion: new EventoConversacionRepository(contexto));

        Task Alertar(Mensaje mensaje)
        {
            if (DetectorExpresionesCriticas.Detectar(mensaje) is { } caso)
                contexto.Add(new AlertaCriticaConversacion(mensaje, caso.Texto, caso.Expresion, _tenant, DateTime.UtcNow));
            return Task.CompletedTask;
        }

        await servicio.ProcesarAsync(await contexto.EventosWebhook.SingleAsync(), CancellationToken.None);
        await contexto.SaveChangesAsync();

        await using var lectura = CrearContexto();
        return (await lectura.EventosWebhook.SingleAsync(), servicio);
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

    /// <summary>Responde lo que diga la prueba, y falla si se llama a un método sin respuesta.</summary>
    public class Doble : DispatchProxy
    {
        private Func<string, object?[], object?> _responder = (_, _) => null;

        public static T De<T>(Func<string, object?[], object?>? responder = null) where T : class
        {
            var doble = Create<T, Doble>();
            if (responder is not null)
                ((Doble)(object)doble)._responder = responder;
            return doble;
        }

        protected override object? Invoke(MethodInfo? metodo, object?[]? argumentos) =>
            _responder(metodo!.Name, argumentos ?? []) ?? throw new NotSupportedException($"El doble no responde a {metodo.Name}.");
    }
}
