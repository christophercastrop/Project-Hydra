using System.Reflection;
using CaeManager.Application.Common;
using CaeManager.Application.Integraciones;
using CaeManager.Domain.Common;
using CaeManager.Domain.Comunicaciones;
using CaeManager.Domain.Integraciones;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Xunit;
using Doble = CaeManager.Web.Tests.LecturasTrasUnCambioDeOtroCircuitoTests.Doble;

namespace CaeManager.Web.Tests;

/// <summary>
/// Un evento de Microsoft 365 con varios correos, que se guardan juntos. Con el <see cref="CaeManagerDbContext"/> real y los
/// índices únicos del modelo: hasta el guardado, la base no conoce lo que ya se ha ingerido del mismo evento.
/// </summary>
public class IngestaDeVariosCorreosTests : HiloReasignadoEnOtroCircuito
{
    private static readonly DateTime Fecha = DateTime.UtcNow.AddMinutes(-30);

    private readonly IMicrosoft365GraphClient _graph = DispatchProxy.Create<IMicrosoft365GraphClient, Buzon>();
    private Guid _buzonId;

    private Buzon Graph => (Buzon)(object)_graph;

    [Fact]
    public async Task Los_correos_de_un_hilo_nuevo_quedan_en_una_conversacion_con_un_acuse_y_el_de_otro_hilo_en_la_suya()
    {
        await SembrarBuzonAsync();
        Graph.Entrega(Correo("msg-1", "hilo-1"), Correo("msg-2", "hilo-1", minutos: 5), Correo("msg-3", "hilo-2"));

        var ingesta = await IngerirAsync();

        ingesta.AcusesPendientes.Select(a => a.MensajeExternoId).Should().Equal("msg-1", "msg-3");
        await using var lectura = CrearContexto(_tenant);
        (await lectura.EventosWebhook.SingleAsync()).Estado.Should().Be(EstadoEventoWebhook.Completado);
        var hilos = await HilosAsync(lectura);
        hilos.Select(h => (h.HiloExternoId, Correos(h))).Should().BeEquivalentTo([("hilo-1", "msg-1 msg-2"), ("hilo-2", "msg-3")]);
        hilos.Single(h => h.HiloExternoId == "hilo-1").FechaUltimoMensajeUtc.Should().Be(Fecha.AddMinutes(5));
    }

    /// <summary>El primero en llegar no tiene por qué ser el más antiguo: la conversación enseña la fecha del último.</summary>
    [Fact]
    public async Task Un_correo_anterior_que_llega_despues_no_atrasa_la_conversacion()
    {
        await SembrarBuzonAsync();
        Graph.Entrega(Correo("msg-1", "hilo-1"), Correo("msg-2", "hilo-1", minutos: -60));

        await IngerirAsync();

        await using var lectura = CrearContexto(_tenant);
        var hilo = (await HilosAsync(lectura)).Should().ContainSingle().Subject;
        Correos(hilo).Should().Be("msg-1 msg-2");
        hilo.FechaUltimoMensajeUtc.Should().Be(Fecha);
    }

    [Fact]
    public async Task Un_correo_repetido_en_el_mismo_aviso_consta_una_vez_y_se_lee_una_vez()
    {
        await SembrarBuzonAsync();
        Graph.Entrega(Correo("msg-1", "hilo-1"), Correo("msg-1", "hilo-1"), Correo("msg-2", "hilo-1"));

        await IngerirAsync();

        Graph.Leidos.Should().Equal("msg-1", "msg-2");
        await using var lectura = CrearContexto(_tenant);
        Correos((await HilosAsync(lectura)).Should().ContainSingle().Subject).Should().Be("msg-1 msg-2");
    }

    /// <summary>El automático se queda en la cerrada mientras no haya otra; en cuanto una persona la continúa, va a la nueva.</summary>
    [Fact]
    public async Task Los_correos_de_un_hilo_cerrado_quedan_en_una_sola_continuacion_sin_acuse()
    {
        var cerrada = new Conversacion("Hilo");
        await SembrarBuzonAsync(cerrada);
        Graph.Entrega(
            Automatico("auto-1"), Correo("msg-1", "hilo-1"), Correo("msg-2", "hilo-1"), Automatico("auto-2"));

        var ingesta = await IngerirAsync();

        ingesta.AcusesPendientes.Should().BeEmpty();
        await using var lectura = CrearContexto(_tenant);
        var hilos = await HilosAsync(lectura);
        hilos.Select(h => (h.ConversacionAnteriorId, Correos(h))).Should().BeEquivalentTo(
            [((Guid?)null, "auto-1"), (cerrada.Id, "auto-2 msg-1 msg-2")]);

        static MensajeGraphDto Automatico(string id) =>
            Correo(id, "hilo-1") with { Cabeceras = [new("Auto-Submitted", "auto-replied")] };
    }

    /// <summary>Un correo que no se puede ingerir se reintenta él; los demás del aviso constan desde el primer intento.</summary>
    [Theory]
    [InlineData("contacto@ejemplo.es", "")]
    [InlineData("con\0tacto@ejemplo.es", "Hola")]
    [InlineData(null, "Hola")]
    public async Task Un_correo_que_no_se_puede_ingerir_no_impide_guardar_los_demas(string? remitente, string cuerpo)
    {
        await SembrarBuzonAsync();
        var malo = Correo("msg-malo", "hilo-1", cuerpo: cuerpo) with { Remitente = remitente ?? new string('a', 320) + "@ejemplo.es" };
        Graph.Entrega(malo, Correo("msg-1", "hilo-1"), Correo("msg-2", "hilo-2"));

        var ingesta = await IngerirAsync();

        ingesta.AcusesPendientes.Select(a => a.MensajeExternoId).Should().Equal("msg-1", "msg-2");
        await ComprobarAsync(intentos: 1);

        (await IngerirAsync()).AcusesPendientes.Should().BeEmpty("los acuses de los demás ya salieron");
        await ComprobarAsync(intentos: 2);

        async Task ComprobarAsync(int intentos)
        {
            await using var lectura = CrearContexto(_tenant);
            (await HilosAsync(lectura)).Select(Correos).Should().BeEquivalentTo("msg-1", "msg-2");
            var evento = await lectura.EventosWebhook.SingleAsync();
            evento.Estado.Should().Be(EstadoEventoWebhook.Pendiente);
            evento.Intentos.Should().Be(intentos);
        }
    }

    [Fact]
    public async Task Lo_que_la_base_no_admite_en_un_correo_se_sustituye_o_se_deja_fuera()
    {
        await SembrarBuzonAsync();
        Graph.Entrega(Correo("msg-1", "hilo-1", cuerpo: "Ho\0la") with
        {
            Asunto = "Con\0sulta",
            Participantes = [new(new string('a', 320) + "@ejemplo.es", RolParticipante.Para), new("a\0@ejemplo.es", RolParticipante.Cc)]
        });

        await IngerirAsync();

        await using var lectura = CrearContexto(_tenant);
        var hilo = (await HilosAsync(lectura)).Should().ContainSingle().Subject;
        hilo.Asunto.Should().Be("Con\uFFFDsulta");
        hilo.Mensajes.Single().CuerpoHtml.Should().Be("Ho\uFFFDla");
        (await lectura.EventosWebhook.SingleAsync()).Estado.Should().Be(EstadoEventoWebhook.Completado);
    }

    private static MensajeGraphDto Correo(string id, string hilo, int minutos = 0, string cuerpo = "Hola") => new(
        id, hilo, "Consulta", "contacto@ejemplo.es", cuerpo, Fecha.AddMinutes(minutos), [], [],
        [new("Authentication-Results", "mx.ejemplo.es; dmarc=pass header.from=ejemplo.es")]);

    private static string Correos(Conversacion hilo) => string.Join(' ', hilo.Mensajes.Select(m => m.MensajeExternoId).Order());

    private Task<List<Conversacion>> HilosAsync(CaeManagerDbContext contexto) => contexto.Conversaciones
        .Include(c => c.Mensajes).Where(c => c.ConexionIntegracionId == _buzonId).ToListAsync();

    /// <summary>Como el servicio en segundo plano: un contexto por ingesta y un único guardado al final.</summary>
    private async Task<IngestaWebhookService> IngerirAsync()
    {
        await using var contexto = CrearContexto(new TenantActualAmbiental { TenantId = _tenant });
        var evento = await contexto.EventosWebhook.SingleAsync();
        evento.MarcarEnProceso();
        var ingesta = IngestaEnUnaConversacionCargadaTests.IngestaDeCorreo(contexto, _graph, Doble.De<IFileStorageService>());
        await ingesta.ProcesarAsync(evento, CancellationToken.None);
        await contexto.SaveChangesAsync();
        return ingesta;
    }

    private async Task SembrarBuzonAsync(params Conversacion[] cerradas)
    {
        await using var siembra = CrearContexto(_tenant);
        foreach (var indice in new[] { "IX_Conversaciones_TenantId_ConexionIntegracionId_HiloExternoId", "IX_Mensajes_TenantId_MensajeExternoId" })
        {
            var orden = siembra.Database.GenerateCreateScript().Split('\n').Single(l => l.StartsWith($"CREATE UNIQUE INDEX \"{indice}\"", StringComparison.Ordinal));
            await siembra.Database.ExecuteSqlRawAsync(orden);
        }

        var buzon = new ConexionIntegracion("cae@ejemplo.es", "Buzón CAE");
        buzon.FijarIdentidadBuzon("identidad-cae");
        buzon.MarcarIdentidadVerificada(DateTime.UtcNow);
        buzon.FijarAcuseAutomatico(true);
        _buzonId = buzon.Id;
        foreach (var hilo in cerradas)
        {
            hilo.AsociarConexion(buzon.Id, "hilo-1");
            hilo.CambiarEstado(EstadoConversacion.Cerrada, DateTime.UtcNow.AddDays(-1));
        }

        siembra.AddRange(cerradas);
        siembra.AddRange(buzon, new CredencialIntegracion(buzon.Id, "refresco-inicial"), new EventoWebhook(buzon.Id, "{}"));
        await siembra.SaveChangesAsync();
    }

    /// <summary>Microsoft 365 con los correos de un aviso, en su orden.</summary>
    public class Buzon : EnviosConCambiosPendientesTests.Proveedor
    {
        private MensajeGraphDto[] _correos = [];

        /// <summary>Cada correo pedido, en orden.</summary>
        public List<string> Leidos { get; } = [];

        public void Entrega(params MensajeGraphDto[] correos) => _correos = correos;

        protected override object? Invoke(MethodInfo? metodo, object?[]? argumentos)
        {
            switch (metodo!.Name)
            {
                case nameof(IMicrosoft365GraphClient.ExtraerMensajeIdsDeNotificacion):
                    return (IReadOnlyList<string>)[.. _correos.Select(c => c.MensajeExternoId)];
                case nameof(IMicrosoft365GraphClient.ObtenerMensajeAsync):
                    var id = argumentos!.OfType<string>().Last();
                    Leidos.Add(id);
                    return Task.FromResult(Result.Exito(_correos.First(c => c.MensajeExternoId == id)));
                default:
                    return base.Invoke(metodo, argumentos);
            }
        }
    }
}
