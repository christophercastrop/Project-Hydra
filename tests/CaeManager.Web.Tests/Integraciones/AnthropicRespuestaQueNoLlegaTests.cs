using System.Collections.Concurrent;
using System.Net;
using System.Text;
using CaeManager.Application.AsistenteIa.Decisiones;
using CaeManager.Application.Common;
using CaeManager.Application.Comunicaciones;
using CaeManager.Application.Comunicaciones.Deteccion;
using CaeManager.Application.DependencyInjection;
using CaeManager.Domain.Common;
using CaeManager.Infrastructure.AsistenteIa;
using CaeManager.Infrastructure.DependencyInjection;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Polly.Timeout;
using Xunit;

namespace CaeManager.Web.Tests.Integraciones;

/// <summary>
/// Los clientes de Anthropic, con su registro real (resiliencia incluida), ante una respuesta que no llega entera, que
/// vence su plazo o que no se puede leer. El reloj es manual: ningún resultado depende de temporizadores reales.
/// </summary>
public sealed class AnthropicRespuestaQueNoLlegaTests
{
    private const string Clave = "sk-ant-de-prueba";
    private const string Documento = "MARCA-DOCUMENTO";
    private const string Respuesta = "MARCA-RESPUESTA";

    /// <summary>Solo corta una prueba colgada: con los plazos en su sitio no se llega a agotar.</summary>
    private static readonly TimeSpan GuardaDePrueba = TimeSpan.FromSeconds(10);

    public enum Cliente
    {
        SegundaOpinion,
        IntencionCae,
        RedaccionRespuesta,
        Asistente,
        Trabajadores,
        VisitaCorreo,
        GestionCorreo,
        RelevanciaCae,
        DecisionesCerradas,
        Ocr,
        ExtraccionEstructurada,
    }

    public static TheoryData<Cliente> Todos => [.. Enum.GetValues<Cliente>()];

    /// <summary>El plazo del cuerpo es el plazo por intento con el que está registrado cada cliente.</summary>
    [Theory]
    [InlineData(Cliente.SegundaOpinion, 60)]
    [InlineData(Cliente.IntencionCae, 30)]
    [InlineData(Cliente.RedaccionRespuesta, 30)]
    [InlineData(Cliente.Asistente, 60)]
    [InlineData(Cliente.Trabajadores, 120)]
    [InlineData(Cliente.VisitaCorreo, 60)]
    [InlineData(Cliente.GestionCorreo, 60)]
    [InlineData(Cliente.RelevanciaCae, 60)]
    [InlineData(Cliente.DecisionesCerradas, 30)]
    [InlineData(Cliente.Ocr, 120)]
    [InlineData(Cliente.ExtraccionEstructurada, 120)]
    public async Task Un_cuerpo_que_deja_de_llegar_se_corta_al_vencer_el_plazo_del_cliente(Cliente cliente, int segundos)
    {
        var parado = NuevaSenal();
        var cuerpo = new CuerpoParado(parado);
        await using var montaje = Componer((_, _) => Task.FromResult(ConCuerpo(cuerpo)));

        var tarea = montaje.LlamarAsync(cliente, CancellationToken.None);
        await parado.Task.WaitAsync(GuardaDePrueba);
        montaje.Reloj.Avanzar(TimeSpan.FromSeconds(segundos - 1));
        cuerpo.Lectura.IsCancellationRequested.Should().BeFalse("todavía está dentro del plazo");
        montaje.Reloj.Avanzar(TimeSpan.FromSeconds(1));
        var error = await tarea.WaitAsync(GuardaDePrueba);

        AfirmarFallo(cliente, error, "TiempoAgotado");
        montaje.Red.Peticiones.Should().Be(1, "un plazo vencido no repite una petición que quizá ya se cobró");
        montaje.AfirmarRegistroLimpio();
    }

    [Theory]
    [MemberData(nameof(Todos))]
    public async Task Un_rechazo_sin_su_cuerpo_sigue_siendo_un_rechazo(Cliente cliente)
    {
        var parado = NuevaSenal();
        await using var montaje = Componer((_, _) =>
            Task.FromResult(ConCuerpo(new CuerpoParado(parado), HttpStatusCode.InternalServerError)));

        var tarea = montaje.LlamarAsync(cliente, CancellationToken.None);
        await parado.Task.WaitAsync(GuardaDePrueba);
        montaje.Reloj.Avanzar(TimeSpan.FromSeconds(120));
        var error = await tarea.WaitAsync(GuardaDePrueba);

        AfirmarFallo(cliente, error, "ErrorApi");
    }

    [Theory]
    [MemberData(nameof(Todos))]
    public async Task Una_conexion_cortada_a_mitad_del_cuerpo_es_un_fallo_de_red(Cliente cliente)
    {
        await using var montaje = Componer((_, _) => Task.FromResult(ConCuerpo(new CuerpoCortado())));

        var error = await montaje.LlamarAsync(cliente, CancellationToken.None).WaitAsync(GuardaDePrueba);

        AfirmarFallo(cliente, error, "ErrorRed");
    }

    public static TheoryData<Cliente, bool> PlazosSinCabeceras()
    {
        var casos = new TheoryData<Cliente, bool>();
        foreach (var cliente in Enum.GetValues<Cliente>())
        {
            casos.Add(cliente, true);
            casos.Add(cliente, false);
        }

        return casos;
    }

    /// <summary>El plazo puede vencer antes de las cabeceras: el de la resiliencia o el de <see cref="HttpClient"/>.</summary>
    [Theory]
    [MemberData(nameof(PlazosSinCabeceras))]
    public async Task Un_plazo_vencido_antes_de_las_cabeceras_es_un_fallo_controlado(Cliente cliente, bool deResiliencia)
    {
        await using var montaje = Componer((_, _) => Task.FromException<HttpResponseMessage>(
            deResiliencia ? new TimeoutRejectedException() : new TaskCanceledException()));

        var error = await montaje.LlamarAsync(cliente, CancellationToken.None).WaitAsync(GuardaDePrueba);

        AfirmarFallo(cliente, error, "TiempoAgotado");
        montaje.Red.Peticiones.Should().Be(1);
    }

    [Theory]
    [MemberData(nameof(Todos))]
    public async Task La_cancelacion_de_quien_llama_se_propaga(Cliente cliente)
    {
        var parado = NuevaSenal();
        await using var montaje = Componer((_, _) => Task.FromResult(ConCuerpo(new CuerpoParado(parado))));
        using var cancelacion = new CancellationTokenSource();

        var tarea = montaje.LlamarAsync(cliente, cancelacion.Token);
        await parado.Task.WaitAsync(GuardaDePrueba);
        await cancelacion.CancelAsync();

        await ((Func<Task>)(() => tarea.WaitAsync(GuardaDePrueba))).Should().ThrowAsync<OperationCanceledException>();
    }

    public static TheoryData<Cliente, string, string> CuerposIlegibles()
    {
        var casos = new TheoryData<Cliente, string, string>();
        foreach (var cliente in Enum.GetValues<Cliente>())
        {
            casos.Add(cliente, $"{Respuesta} no es json", "utf-8");
            casos.Add(cliente, "{\"content\":[{\"type\":\"text\",\"text\":\"" + Respuesta, "utf-8");
            casos.Add(cliente, "", "utf-8");
            casos.Add(cliente, "{}", "juego-que-no-existe");
        }

        return casos;
    }

    [Theory]
    [MemberData(nameof(CuerposIlegibles))]
    public async Task Un_cuerpo_que_no_es_json_es_una_respuesta_invalida(Cliente cliente, string cuerpo, string juego)
    {
        await using var montaje = Componer((_, _) => Task.FromResult(Json(cuerpo, juego)));

        var error = await montaje.LlamarAsync(cliente, CancellationToken.None).WaitAsync(GuardaDePrueba);

        AfirmarFallo(cliente, error, "RespuestaInvalida");
        montaje.AfirmarRegistroLimpio();
    }

    public static TheoryData<Cliente, string> FormasInesperadas()
    {
        var casos = new TheoryData<Cliente, string>();
        foreach (var cliente in Enum.GetValues<Cliente>())
        {
            foreach (var cuerpo in new[]
                     {
                         "null", "{}", """{"content":null}""", """{"content":[null]}""",
                         // Con la parada completa también la segunda opinión llega a leer «content».
                         """{"stop_reason":"end_turn"}""", """{"stop_reason":"end_turn","content":null}""",
                         """{"stop_reason":"end_turn","content":[null]}""",
                     })
                casos.Add(cliente, cuerpo);
        }

        return casos;
    }

    [Theory]
    [MemberData(nameof(FormasInesperadas))]
    public async Task Un_json_sin_la_forma_esperada_es_un_fallo_controlado(Cliente cliente, string cuerpo)
    {
        await using var montaje = Componer((_, _) => Task.FromResult(Json(cuerpo)));

        var error = await montaje.LlamarAsync(cliente, CancellationToken.None).WaitAsync(GuardaDePrueba);

        AfirmarFallo(cliente, error, cliente == Cliente.DecisionesCerradas ? "RespuestaInvalida" : "RespuestaVacia");
    }

    [Theory]
    [InlineData(Cliente.Trabajadores, "[null]")]
    [InlineData(Cliente.GestionCorreo, """{"esActualizacionDocumento":true,"confianza":90,"items":[null]}""")]
    public async Task Un_elemento_nulo_en_la_lista_del_modelo_es_una_respuesta_invalida(Cliente cliente, string texto)
    {
        var sobre = System.Text.Json.JsonSerializer.Serialize(
            new { content = new[] { new { type = "text", text = texto } }, stop_reason = "end_turn" });
        await using var montaje = Componer((_, _) => Task.FromResult(Json(sobre)));

        var error = await montaje.LlamarAsync(cliente, CancellationToken.None).WaitAsync(GuardaDePrueba);

        AfirmarFallo(cliente, error, "RespuestaInvalida");
    }

    /// <summary>
    /// La segunda opinión no tiene códigos (devuelve null, representado aquí como null) y la redacción tiene uno solo
    /// para todo lo que la deja sin borrador.
    /// </summary>
    private static void AfirmarFallo(Cliente cliente, Error? error, string codigo)
    {
        var esperado = cliente switch
        {
            Cliente.SegundaOpinion => null,
            Cliente.IntencionCae => $"DeteccionIntencionCae.{codigo}",
            Cliente.RedaccionRespuesta => "Sugerencia.NoDisponible",
            Cliente.Asistente => $"AsistenteIa.{codigo}",
            Cliente.Trabajadores => $"ExtraccionTrabajadores.{codigo}",
            Cliente.VisitaCorreo => $"DeteccionVisitaCorreo.{codigo}",
            Cliente.GestionCorreo => $"DeteccionGestionCorreo.{codigo}",
            Cliente.RelevanciaCae => $"DeteccionRelevanciaCae.{codigo}",
            Cliente.DecisionesCerradas => $"DecisionCerrada.{codigo}",
            _ => $"DocumentAIProvider.{codigo}",
        };

        error?.Codigo.Should().Be(esperado);
        if (esperado is not null)
            error.Should().NotBeNull("la llamada tiene que terminar en fallo");
        if (error is not null)
            error.Mensaje.Should().NotContain(Clave).And.NotContain(Documento).And.NotContain(Respuesta);
    }

    private static TaskCompletionSource NuevaSenal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static HttpResponseMessage ConCuerpo(HttpContent cuerpo, HttpStatusCode estado = HttpStatusCode.OK) =>
        new(estado) { Content = cuerpo };

    private static HttpResponseMessage Json(string cuerpo, string juego = "utf-8")
    {
        var contenido = new ByteArrayContent(Encoding.UTF8.GetBytes(cuerpo));
        contenido.Headers.TryAddWithoutValidation("Content-Type", $"application/json; charset={juego}");
        return ConCuerpo(contenido);
    }

    private static Montaje Componer(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> responder)
    {
        var configuracion = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:CaeManagerDb"] = "Host=localhost;Database=no_se_conecta;Username=x;Password=x",
            ["ConnectionStrings:CaeManagerDbRuntime"] = "Host=localhost;Database=no_se_conecta;Username=x;Password=x",
            ["DataProtection:PermitirClavesSinCifrar"] = "true",
            ["Anthropic:ApiKey"] = Clave,
            ["Anthropic:AgenteActivo"] = "true",
        }).Build();

        var red = new ManejadorDeRed(responder);
        var reloj = new RelojManual();
        var registro = new Registro();

        var servicios = new ServiceCollection();
        servicios.AddSingleton<IConfiguration>(configuracion);
        // Antes que AddApplication, que solo registra el reloj del sistema si no hay ninguno.
        servicios.AddSingleton<TimeProvider>(reloj);
        servicios.AddLogging(constructor => constructor.AddProvider(registro));
        servicios.AddApplication();
        servicios.AddInfrastructure(configuracion, new EntornoDeProduccion());

        // Los nombres son los que AddHttpClient<T> da a cada cliente tipado.
        foreach (var nombre in new[]
                 {
                     nameof(ISegundaOpinionCriticaIa), nameof(IDeteccionIntencionCaeService), nameof(IRedaccionRespuestaIa),
                     nameof(IAsistenteIaService), nameof(AnthropicExtraccionTrabajadoresIaService),
                     nameof(IDeteccionVisitaCorreoService), nameof(IDeteccionGestionCorreoService),
                     nameof(IDeteccionRelevanciaCaeService), nameof(IDecisionesCerradasAsistenteService),
                     nameof(AnthropicDocumentAIProvider),
                 })
            servicios.AddHttpClient(nombre).ConfigurePrimaryHttpMessageHandler(() => red);

        return new Montaje(servicios.BuildServiceProvider(), red, reloj, registro);
    }

    private sealed record Montaje(ServiceProvider Servicios, ManejadorDeRed Red, RelojManual Reloj, Registro Registro)
        : IAsyncDisposable
    {
        /// <summary>El error de la llamada, o null si no lo hay (la segunda opinión nunca lo tiene).</summary>
        public async Task<Error?> LlamarAsync(Cliente cliente, CancellationToken cancelacion)
        {
            static Error? De<T>(Result<T> resultado) => resultado.EsFallido ? resultado.Error : null;
            T Pedir<T>() where T : notnull => Servicios.GetRequiredService<T>();

            switch (cliente)
            {
                case Cliente.SegundaOpinion:
                    (await Pedir<ISegundaOpinionCriticaIa>().EvaluarAsync(Documento, cancelacion)).Should().BeNull();
                    return null;
                case Cliente.IntencionCae:
                    return De(await Pedir<IDeteccionIntencionCaeService>().DetectarAsync(Documento, cancelacion));
                case Cliente.RedaccionRespuesta:
                    return De(await Pedir<IRedaccionRespuestaIa>().RedactarAsync("Asunto", Documento, cancelacion));
                case Cliente.Asistente:
                    return De(await Pedir<IAsistenteIaService>()
                        .PreguntarAsync([new MensajeChatDto(RolMensajeChat.Usuario, Documento)], cancelacion));
                case Cliente.Trabajadores:
                    return De(await Pedir<AnthropicExtraccionTrabajadoresIaService>().ExtraerAsync([1, 2, 3], cancelacion));
                case Cliente.VisitaCorreo:
                    return De(await Pedir<IDeteccionVisitaCorreoService>()
                        .DetectarAsync(Documento, [], new DateOnly(2026, 10, 9), cancelacion));
                case Cliente.GestionCorreo:
                    return De(await Pedir<IDeteccionGestionCorreoService>().DetectarAsync(Documento, [], [], cancelacion));
                case Cliente.RelevanciaCae:
                    return De(await Pedir<IDeteccionRelevanciaCaeService>().DetectarAsync([new(string.Empty, Documento)], cancelacion));
                case Cliente.DecisionesCerradas:
                    return De(await Pedir<IDecisionesCerradasAsistenteService>().ClasificarOrdenAsync(Documento, cancelacion));
                case Cliente.Ocr:
                    return De(await Pedir<AnthropicDocumentAIProvider>()
                        .ExtraerTextoAsync([1, 2, 3], "documento.pdf", cancelacion));
                default:
                    return De(await Pedir<AnthropicDocumentAIProvider>()
                        .ExtraerEstructuradoAsync(Documento, "Formación", cancelacion));
            }
        }

        public void AfirmarRegistroLimpio() =>
            Registro.Lineas.Should().NotContain(linea =>
                linea.Contains(Clave) || linea.Contains(Documento) || linea.Contains(Respuesta));

        public ValueTask DisposeAsync() => Servicios.DisposeAsync();
    }

    private sealed class Registro : ILoggerProvider, ILogger
    {
        public ConcurrentQueue<string> Lineas { get; } = new();

        public ILogger CreateLogger(string categoryName) => this;

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Lineas.Enqueue($"{formatter(state, exception)} {exception}");

        public void Dispose() { }
    }

    private sealed class ManejadorDeRed(
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> responder) : HttpMessageHandler
    {
        private int _peticiones;

        public int Peticiones => _peticiones;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _peticiones);
            return responder(request, cancellationToken);
        }

        // La factoría libera su manejador primario; este es de la prueba y no tiene nada que liberar.
        protected override void Dispose(bool disposing) { }
    }

    /// <summary>Cuerpo que no llega a entregar nada: solo termina si se cancela la lectura.</summary>
    private sealed class CuerpoParado(TaskCompletionSource parado) : HttpContent
    {
        /// <summary>El token con el que se está leyendo.</summary>
        public CancellationToken Lectura { get; private set; }

        protected override Task<Stream> CreateContentReadStreamAsync() =>
            Task.FromResult<Stream>(new Flujo(async cancelacion =>
            {
                await EsperarAsync(cancelacion);
                return 0;
            }));

        private async Task EsperarAsync(CancellationToken cancelacion)
        {
            Lectura = cancelacion;
            parado.TrySetResult();
            await Task.Delay(Timeout.Infinite, cancelacion);
        }

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
            SerializeToStreamAsync(stream, context, CancellationToken.None);

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken cancellationToken) =>
            EsperarAsync(cancellationToken);

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }
    }

    /// <summary>Cuerpo que pierde la conexión antes de llegar.</summary>
    private sealed class CuerpoCortado : HttpContent
    {
        protected override Task<Stream> CreateContentReadStreamAsync() =>
            Task.FromResult<Stream>(new Flujo(_ => throw new HttpIOException(HttpRequestError.ResponseEnded)));

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
            throw new HttpIOException(HttpRequestError.ResponseEnded);

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }
    }

    private sealed class Flujo(Func<CancellationToken, ValueTask<int>> leer) : Stream
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            leer(cancellationToken);

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    /// <summary>Reloj que solo avanza cuando la prueba lo dice, con sus temporizadores.</summary>
    private sealed class RelojManual : TimeProvider
    {
        private readonly object _cerrojo = new();
        private readonly List<Temporizador> _temporizadores = [];
        private TimeSpan _transcurrido;

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var temporizador = new Temporizador(this, () => callback(state));
            lock (_cerrojo)
                _temporizadores.Add(temporizador);
            temporizador.Change(dueTime, period);
            return temporizador;
        }

        public void Avanzar(TimeSpan cuanto)
        {
            List<Temporizador> vencidos;
            lock (_cerrojo)
            {
                _transcurrido += cuanto;
                vencidos = _temporizadores.Where(t => t.Vence <= _transcurrido).ToList();
                foreach (var vencido in vencidos)
                    vencido.Vence = null;
            }

            foreach (var vencido in vencidos)
                vencido.Disparar();
        }

        private sealed class Temporizador(RelojManual reloj, Action disparar) : ITimer
        {
            public TimeSpan? Vence { get; set; }

            public Action Disparar { get; } = disparar;

            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
                lock (reloj._cerrojo)
                    Vence = dueTime == Timeout.InfiniteTimeSpan ? null : reloj._transcurrido + dueTime;
                return true;
            }

            public void Dispose()
            {
                lock (reloj._cerrojo)
                    reloj._temporizadores.Remove(this);
            }

            public ValueTask DisposeAsync()
            {
                Dispose();
                return ValueTask.CompletedTask;
            }
        }
    }

    private sealed class EntornoDeProduccion : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = Environments.Production;
        public string ApplicationName { get; set; } = "CaeManager.Web";
        public string ContentRootPath { get; set; } = AppContext.BaseDirectory;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }
}
