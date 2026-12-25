using System.Net;
using System.Text.Json;
using CaeManager.Application.Common;
using CaeManager.Application.Seguridad.Incidentes;
using CaeManager.Infrastructure.Seguridad.Incidentes;
using CaeManager.Web.Tests.Email;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace CaeManager.Web.Tests;

public class AlertaIncidenteSeguridadTests
{
    private const string Correo = "persona@ejemplo.test";
    private static readonly Guid Incidente = Guid.Parse("11111111-2222-3333-4444-555555555555");

    [Fact]
    public async Task El_canal_HTTP_solo_envia_el_identificador_y_el_enlace()
    {
        var manejador = new ManejadorGrabador(HttpStatusCode.OK);
        var canal = new CanalAlertaIncidenteSeguridadHttp(new FabricaClientes(manejador), Options.Create(new OpcionesIncidentesSeguridad
        {
            UrlAlertaSaliente = "https://alertas.example/heartbeat/fail",
            UrlBasePlataforma = "https://app.example",
        }));

        canal.Activo.Should().BeTrue();
        await canal.EnviarAsync(Incidente);

        manejador.Peticiones.Should().ContainSingle();
        var (metodo, uri, cuerpo) = manejador.Peticiones[0];
        metodo.Should().Be(HttpMethod.Post);
        uri.Should().Be(new Uri("https://alertas.example/heartbeat/fail"));

        using var json = JsonDocument.Parse(cuerpo);
        json.RootElement.EnumerateObject().Select(p => p.Name).Should().BeEquivalentTo(["incidenteId", "enlace"],
            "la alerta no lleva datos personales ni nombres de Tenant: solo el id y el enlace");
        json.RootElement.GetProperty("incidenteId").GetGuid().Should().Be(Incidente);
        json.RootElement.GetProperty("enlace").GetString().Should().Be("https://app.example/plataforma/incidentes/11111111-2222-3333-4444-555555555555");
    }

    [Fact]
    public async Task El_canal_HTTP_sin_URL_esta_desactivado_y_no_envia()
    {
        var manejador = new ManejadorGrabador(HttpStatusCode.OK);
        var canal = new CanalAlertaIncidenteSeguridadHttp(new FabricaClientes(manejador), Options.Create(new OpcionesIncidentesSeguridad()));

        canal.Activo.Should().BeFalse();
        await canal.EnviarAsync(Incidente);
        manejador.Peticiones.Should().BeEmpty();
    }

    [Fact]
    public async Task Un_estado_de_error_lanza_para_que_la_cola_reintente()
    {
        var canal = new CanalAlertaIncidenteSeguridadHttp(new FabricaClientes(new ManejadorGrabador(HttpStatusCode.ServiceUnavailable)),
            Options.Create(new OpcionesIncidentesSeguridad { UrlAlertaSaliente = "https://alertas.example/x" }));

        await FluentActions.Awaiting(() => canal.EnviarAsync(Incidente)).Should().ThrowAsync<HttpRequestException>();
    }

    [Fact]
    public async Task La_cola_reintenta_y_si_el_canal_sigue_fallando_cae_a_la_alerta_operativa()
    {
        var canal = new CanalFalso { FallosAntesDeExito = int.MaxValue };
        var operativa = new AlertaOperativaFalsa();
        var esperas = new List<TimeSpan>();
        var registro = new RegistroQueCapturaTodo<ColaAlertasIncidenteSeguridad>();
        var cola = new ColaAlertasIncidenteSeguridad(canal, operativa, registro,
            (espera, _) => { esperas.Add(espera); return Task.CompletedTask; });

        (await cola.EnviarConReintentosAsync(Incidente, CancellationToken.None)).Should().BeFalse();

        canal.Intentos.Should().Be(ColaAlertasIncidenteSeguridad.EsperasEntreIntentos.Length + 1);
        esperas.Should().Equal(ColaAlertasIncidenteSeguridad.EsperasEntreIntentos);
        operativa.Mensajes.Should().ContainSingle().Which.Should().Contain(Incidente.ToString("D"))
            .And.Subject.As<string>().Length.Should().BeLessThan(200);
        registro.DebeEstarLimpioDeDatosPersonales(Correo);
        var reintentos = registro.Entradas.Where(entrada => entrada.Nivel == LogLevel.Warning).ToList();
        reintentos.Should().HaveCount(ColaAlertasIncidenteSeguridad.EsperasEntreIntentos.Length);
        for (var i = 0; i < reintentos.Count; i++)
            reintentos[i].Contenido.Should().Contain($"Falló el intento {i + 1} de alerta del incidente de seguridad {Incidente}; se reintenta.")
                .And.Contain($"IncidenteId={Incidente}").And.Contain("Diagnostico=HttpRequestException");
        registro.Entradas.Should().ContainSingle(entrada => entrada.Nivel == LogLevel.Error).Which.Contenido.Should()
            .Contain($"La alerta del incidente de seguridad {Incidente} no salió tras {canal.Intentos} intentos.")
            .And.Contain($"IncidenteId={Incidente}").And.Contain("Diagnostico=HttpRequestException");
    }

    [Fact]
    public void Un_fallo_al_encolar_registra_el_Incidente_y_el_diagnostico()
    {
        var registro = new RegistroQueCapturaTodo<ColaAlertasIncidenteSeguridad>();
        var cola = new ColaAlertasIncidenteSeguridad(new CanalFalso { FallarAlConsultar = true },
            new AlertaOperativaFalsa(), registro);

        cola.Encolar(Incidente);

        registro.DebeEstarLimpioDeDatosPersonales(Correo);
        registro.Entradas.Should().ContainSingle(entrada => entrada.Nivel == LogLevel.Error).Which.Contenido.Should()
            .Contain($"No se pudo encolar la alerta del incidente de seguridad {Incidente}.")
            .And.Contain($"IncidenteId={Incidente}").And.Contain("Diagnostico=InvalidOperationException");
    }

    [Fact]
    public async Task La_cola_para_al_primer_envio_correcto()
    {
        var canal = new CanalFalso { FallosAntesDeExito = 1 };
        var operativa = new AlertaOperativaFalsa();
        var cola = new ColaAlertasIncidenteSeguridad(canal, operativa, NullLogger<ColaAlertasIncidenteSeguridad>.Instance,
            (_, _) => Task.CompletedTask);

        (await cola.EnviarConReintentosAsync(Incidente, CancellationToken.None)).Should().BeTrue();
        canal.Intentos.Should().Be(2);
        operativa.Mensajes.Should().BeEmpty();
    }

    [Fact]
    public void Con_el_canal_desactivado_encolar_no_lanza_y_avisa_por_la_alerta_operativa()
    {
        var operativa = new AlertaOperativaFalsa();
        var cola = new ColaAlertasIncidenteSeguridad(new CanalAlertaIncidenteSeguridadNulo(), operativa,
            NullLogger<ColaAlertasIncidenteSeguridad>.Instance);

        FluentActions.Invoking(() => cola.Encolar(Incidente)).Should().NotThrow();
        operativa.Mensajes.Should().ContainSingle().Which.Should().Contain(Incidente.ToString("D"));
    }

    [Fact]
    public async Task El_servicio_pasa_periodicamente_por_las_aplazadas_y_un_fallo_no_detiene_la_pasada_siguiente()
    {
        var (canal, reloj) = (new CanalFalso(), new RelojManual());
        var cola = CrearCola(canal, new AlertaOperativaFalsa());
        var aplazadas = new AplazadasFalsas { AlPasar = pasada => { if (pasada == 1) throw new InvalidOperationException(Correo); cola.Encolar(Incidente); } };
        var registro = new RegistroQueCapturaTodo<EnvioAlertasIncidenteSeguridadHostedService>();
        using var servicio = new EnvioAlertasIncidenteSeguridadHostedService(cola, aplazadas, reloj, registro);
        await ArrancarAsync(servicio, reloj);
        aplazadas.Pasadas.Should().Be(0);

        reloj.Avanzar(EnvioAlertasIncidenteSeguridadHostedService.IntervaloAplazadas);
        await HastaQueAsync(() => aplazadas.Pasadas == 1);
        reloj.Avanzar(EnvioAlertasIncidenteSeguridadHostedService.IntervaloAplazadas);
        await HastaQueAsync(() => canal.Enviados.Count == 1);
        await servicio.StopAsync(CancellationToken.None);

        canal.Enviados.Should().Equal(Incidente);
        registro.DebeEstarLimpioDeDatosPersonales(Correo);
        registro.Entradas.Should().ContainSingle(entrada => entrada.Nivel == LogLevel.Error).Which.Contenido.Should()
            .Contain("Falló una pasada de alertas aplazadas").And.Contain("Diagnostico=InvalidOperationException");
        reloj.TemporizadoresVivos.Should().Be(0);
    }

    [Fact]
    public async Task En_una_parada_ordenada_las_aplazadas_se_encolan_y_se_envian_antes_de_terminar()
    {
        var (canal, operativa, reloj) = (new CanalFalso(), new AlertaOperativaFalsa(), new RelojManual());
        var cola = CrearCola(canal, operativa);
        var aplazadas = new AplazadasFalsas { AlParar = () => cola.Encolar(Incidente) };
        using var servicio = new EnvioAlertasIncidenteSeguridadHostedService(
            cola, aplazadas, reloj, NullLogger<EnvioAlertasIncidenteSeguridadHostedService>.Instance);
        await ArrancarAsync(servicio, reloj);
        canal.Enviados.Should().BeEmpty();

        await servicio.StopAsync(CancellationToken.None);

        canal.Enviados.Should().Equal(Incidente);
        operativa.Mensajes.Should().BeEmpty();
    }

    [Fact]
    public async Task Una_alerta_que_esperaba_su_reintento_se_intenta_otra_vez_al_parar()
    {
        var (canal, reloj) = (new CanalFalso { FallosAntesDeExito = 1 }, new RelojManual());
        var cola = CrearCola(canal, new AlertaOperativaFalsa());
        using var servicio = new EnvioAlertasIncidenteSeguridadHostedService(
            cola, new AplazadasFalsas(), reloj, NullLogger<EnvioAlertasIncidenteSeguridadHostedService>.Instance);
        await ArrancarAsync(servicio, reloj);
        var enCola = Guid.NewGuid();
        cola.Encolar(Incidente);
        await HastaQueAsync(() => canal.Intentos == 1);
        cola.Encolar(enCola);

        await servicio.StopAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(30));

        canal.Enviados.Should().BeEquivalentTo([Incidente, enCola], "también sale lo que esperaba detrás en la cola");
    }

    [Fact]
    public async Task Si_al_parar_el_canal_falla_la_alerta_cae_a_la_alerta_operativa_y_se_sigue_con_la_siguiente()
    {
        var (canal, operativa) = (new CanalFalso { FallosAntesDeExito = 1 }, new AlertaOperativaFalsa());
        var cola = CrearCola(canal, operativa);
        var otro = Guid.NewGuid();
        cola.Encolar(Incidente);
        cola.Encolar(otro);

        await cola.EnviarRestantesAsync(EnvioAlertasIncidenteSeguridadHostedService.PlazoDeParada);

        canal.Enviados.Should().Equal(otro);
        operativa.Mensajes.Should().ContainSingle().Which.Should().Contain(Incidente.ToString("D"));
    }

    /// <summary>La espera entre intentos no termina sola: solo la corta la parada.</summary>
    private static ColaAlertasIncidenteSeguridad CrearCola(CanalFalso canal, AlertaOperativaFalsa operativa)
        => new(canal, operativa, NullLogger<ColaAlertasIncidenteSeguridad>.Instance, (_, ct) => Task.Delay(Timeout.InfiniteTimeSpan, ct));

    /// <summary>Arranca y espera a que el servicio haya armado su temporizador, señal de que sus dos bucles corren.</summary>
    private static async Task ArrancarAsync(EnvioAlertasIncidenteSeguridadHostedService servicio, RelojManual reloj)
    {
        await servicio.StartAsync(CancellationToken.None);
        await HastaQueAsync(() => reloj.TemporizadoresVivos == 1);
    }

    private static async Task HastaQueAsync(Func<bool> condicion)
    {
        using var limite = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        while (!condicion())
            await Task.Delay(10, limite.Token);
    }

    private sealed class AplazadasFalsas : IAlertasAplazadasIncidenteSeguridad
    {
        private volatile int _pasadas;

        public Action<int>? AlPasar { get; init; }
        public Action? AlParar { get; init; }
        public int Pasadas => _pasadas;

        public void EncolarVencidas() => AlPasar?.Invoke(++_pasadas);
        public void EncolarTodas() => AlParar?.Invoke();
    }

    private sealed class CanalFalso : ICanalAlertaIncidenteSeguridad
    {
        private readonly System.Collections.Concurrent.ConcurrentQueue<Guid> _enviados = new();
        private volatile int _intentos;

        public int FallosAntesDeExito { get; init; }
        public bool FallarAlConsultar { get; init; }
        public int Intentos => _intentos;
        public IReadOnlyCollection<Guid> Enviados => _enviados;
        public bool Activo => FallarAlConsultar ? throw new InvalidOperationException(Correo) : true;

        public Task EnviarAsync(Guid incidenteId, CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            if (++_intentos <= FallosAntesDeExito)
                throw new HttpRequestException(Correo);
            _enviados.Enqueue(incidenteId);
            return Task.CompletedTask;
        }
    }

    private sealed class AlertaOperativaFalsa : IAlertaOperativa
    {
        public List<string> Mensajes { get; } = [];
        public void Emitir(string mensaje, NivelAlertaOperativa nivel) => Mensajes.Add(mensaje);
        public void CapturarExcepcion(Exception excepcion) { }
        public void DejarMigaDePan(string mensaje) { }
        public IDisposable IniciarAmbitoDeCaptura() => new Nada();

        private sealed class Nada : IDisposable
        {
            public void Dispose() { }
        }
    }

    private sealed class FabricaClientes(HttpMessageHandler manejador) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(manejador, disposeHandler: false);
    }

    private sealed class ManejadorGrabador(HttpStatusCode estado) : HttpMessageHandler
    {
        public List<(HttpMethod Metodo, Uri Uri, string Cuerpo)> Peticiones { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var cuerpo = request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken);
            Peticiones.Add((request.Method, request.RequestUri!, cuerpo));
            return new HttpResponseMessage(estado);
        }
    }
}
