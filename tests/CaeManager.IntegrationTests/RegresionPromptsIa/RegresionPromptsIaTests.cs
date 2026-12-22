using System.Globalization;
using System.Net;
using CaeManager.Application.DocumentosIa.Common;
using CaeManager.Infrastructure.AsistenteIa;
using FluentAssertions;
using FluentAssertions.Execution;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace CaeManager.IntegrationTests.RegresionPromptsIa;

/// <summary>
/// Suite de regresión de prompts (MACRO_PLAN § 6.6, "cada cambio de
/// prompt/modelo corre contra el corpus en CI como cualquier otro test"):
/// llama a la ruta real de extracción estructurada de cada
/// <see cref="IDocumentAIProvider"/> configurado (Anthropic,
/// nunca un doble) contra <see cref="CorpusRegresionIa"/> y compara el
/// resultado contra lo esperado. Sin esto, 6.1 (validación automática con
/// umbral de confianza) no tendría red de seguridad: un prompt que empeora
/// solo se detectaría a ojo, revisando /auditoria-ia después de que ya
/// afectó a documentos reales.
///
/// Cada método corre contra un proveedor distinto y se salta a sí mismo si
/// ese proveedor no tiene clave real configurada en este entorno (ver
/// <see cref="TheorySiHayClaveIaAttribute"/>) — no bloquea CI por falta de
/// credenciales, pero exige exactamente cero cambios de código para
/// activarse en cuanto la clave exista: basta con exportar
/// <c>Anthropic__ApiKey</c>
/// (mismas variables que usaría la app en producción, ver AnthropicOptions
/// et al.) en el entorno donde corran los tests.
/// </summary>
public class RegresionPromptsIaTests
{
    [TheorySiHayClaveIa(AnthropicOptions.SeccionConfiguracion)]
    [MemberData(nameof(CorpusRegresionIa.ComoTheoryData), MemberType = typeof(CorpusRegresionIa))]
    public async Task Anthropic_extrae_los_campos_esperados_del_corpus(DocumentoCorpusIa documento)
    {
        var (proveedor, registro) = CrearProveedor<AnthropicDocumentAIProvider>();

        await EjecutarYVerificarAsync(proveedor, registro, documento);
    }

    /// <summary>
    /// Sin clave ni red: fija que una llamada rechazada sigue siendo un fallo y que su mensaje permite distinguir la
    /// causa. No empieza por <c>Anthropic_</c> para quedar fuera del filtro de <c>integraciones-con-clave.yml</c>,
    /// que solo cuenta las llamadas reales.
    /// </summary>
    [Fact]
    public async Task Un_rechazo_del_proveedor_falla_diciendo_estado_y_correlacion_sin_clave_ni_cuerpo()
    {
        var configuracion = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                [$"{AnthropicOptions.SeccionConfiguracion}:ApiKey"] = "credencial-ficticia",
            })
            .Build();
        var (proveedor, registro) =
            CrearProveedor<AnthropicDocumentAIProvider>(configuracion, new TransporteQueRechaza());

        var comprobar = () => EjecutarYVerificarAsync(proveedor, registro, CorpusRegresionIa.Documentos[0]);

        var mensaje = (await comprobar.Should().ThrowAsync<Exception>()).Which.Message;
        mensaje.Should().Contain("429").And.Contain("request-id=req_ficticio")
            .And.NotContain("credencial-ficticia").And.NotContain("cuerpo-ficticio");
    }

    /// <summary>
    /// Contenedor de DI mínimo, no la app entera: lee las mismas secciones
    /// de configuración que <c>InfrastructureServiceCollectionExtensions</c>
    /// registra en producción, mediante variables de entorno (sin
    /// appsettings.Development.json ni user-secrets para estas opciones en
    /// este repo — ver MACRO_PLAN § 6.6). Deliberadamente no se hace
    /// <c>Dispose</c> del ServiceProvider: haría inservible el HttpClient
    /// resuelto antes de que termine la llamada async que lo usa.
    /// </summary>
    private static (TProvider Proveedor, RegistroDelProveedor Registro) CrearProveedor<TProvider>(
        IConfiguration? configuracion = null, HttpMessageHandler? transporte = null)
        where TProvider : class, IDocumentAIProvider
    {
        configuracion ??= new ConfigurationBuilder().AddEnvironmentVariables().Build();
        var registro = new RegistroDelProveedor(typeof(TProvider).FullName!);

        var servicios = new ServiceCollection();
        servicios.AddSingleton(configuracion);
        servicios.AddLogging(builder => builder.AddProvider(registro));
        servicios.Configure<AnthropicOptions>(configuracion.GetSection(AnthropicOptions.SeccionConfiguracion));
        var cliente = servicios.AddHttpClient<TProvider>();
        if (transporte is not null)
            cliente.ConfigurePrimaryHttpMessageHandler(() => transporte);

        return (servicios.BuildServiceProvider().GetRequiredService<TProvider>(), registro);
    }

    private static async Task EjecutarYVerificarAsync(
        IDocumentAIProvider proveedor, RegistroDelProveedor registro, DocumentoCorpusIa documento)
    {
        var resultado = await proveedor.ExtraerEstructuradoAsync(documento.Texto, documento.TipoEsperado);

        // Como argumento y no como formato: lo registrado puede traer llaves.
        resultado.EsExitoso.Should().BeTrue(
            "{0}",
            resultado.EsFallido
                ? $"la extracción de \"{documento.Nombre}\" falló: {resultado.Error.Codigo} — {resultado.Error.Mensaje} " +
                  $"Registro del proveedor: {registro}"
                : string.Empty);

        var extraido = resultado.Valor;

        // Todas las comprobaciones en un ámbito y con lo que dijo el modelo: cada
        // ejecución gasta saldo y no se puede repetir igual, así que un fallo tiene
        // que contar de una vez si cayó solo la confianza o también los campos, y por qué.
        using var ambito = new AssertionScope();
        ambito.AddReportable("modelo", extraido.ModeloExacto ?? "(sin informar)");
        ambito.AddReportable("confianza", extraido.ConfianzaGeneral.ToString(CultureInfo.InvariantCulture));
        ambito.AddReportable("notas del modelo", extraido.NotasValidacion ?? "(sin notas)");
        ambito.AddReportable("registro del proveedor", registro.ToString());

        // Umbral deliberadamente bajo (ver DocumentoCorpusIa.ConfianzaMinimaEsperada):
        // el objetivo no es afinar el modelo, es detectar una caída brusca de
        // confianza que delate un prompt roto — no penalizar variación normal.
        extraido.ConfianzaGeneral.Should().BeGreaterThanOrEqualTo(
            documento.ConfianzaMinimaEsperada,
            $"confianza sospechosamente baja en \"{documento.Nombre}\" — posible regresión de prompt/modelo");

        foreach (var (campo, esperado) in documento.CamposExactos)
        {
            extraido.Campos.GetValueOrDefault(campo).Should().Be(
                esperado, $"el campo \"{campo}\" de \"{documento.Nombre}\" es estructurado y sin ambigüedad de redacción");
        }

        foreach (var (campo, fragmentoEsperado) in documento.CamposQueDebenContener)
        {
            var valor = extraido.Campos.GetValueOrDefault(campo);
            valor.Should().NotBeNullOrWhiteSpace($"el campo \"{campo}\" de \"{documento.Nombre}\" debía extraerse");
            valor!.Should().ContainEquivalentOf(
                fragmentoEsperado, $"el campo \"{campo}\" de \"{documento.Nombre}\" debía mencionar \"{fragmentoEsperado}\"");
        }
    }

    /// <summary>
    /// Avisos y errores del proveedor, para el mensaje de fallo: ahí deja el código de estado HTTP y el identificador
    /// de correlación. Solo recoge la categoría del propio proveedor: la de <c>HttpClient</c> puede escribir las
    /// cabeceras de la petición, y la clave viaja en una.
    /// </summary>
    private sealed class RegistroDelProveedor(string categoria) : ILoggerProvider, ILogger
    {
        private readonly List<string> _entradas = [];

        public ILogger CreateLogger(string categoryName) => categoryName == categoria ? this : NullLogger.Instance;

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Warning;

        public void Log<TState>(
            LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (IsEnabled(logLevel))
                _entradas.Add($"{logLevel}: {formatter(state, exception)}");
        }

        public override string ToString() =>
            _entradas.Count == 0 ? "(sin avisos ni errores)" : string.Join(" | ", _entradas);

        public void Dispose()
        {
        }
    }

    private sealed class TransporteQueRechaza : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var respuesta = new HttpResponseMessage(HttpStatusCode.TooManyRequests)
            {
                Content = new StringContent("cuerpo-ficticio"),
            };
            respuesta.Headers.Add("request-id", "req_ficticio");
            return Task.FromResult(respuesta);
        }
    }
}
