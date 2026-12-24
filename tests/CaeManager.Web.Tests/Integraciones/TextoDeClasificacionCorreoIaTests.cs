using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using CaeManager.Application.Common;
using CaeManager.Application.Comunicaciones.Deteccion;
using CaeManager.Application.Cumplimiento;
using CaeManager.Domain.Comunicaciones;
using CaeManager.Infrastructure.AsistenteIa;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace CaeManager.Web.Tests.Integraciones;

/// <summary>
/// Qué texto sale al proveedor al clasificar un correo entrante: el de cada mensaje ya en texto plano, desde su
/// principio, con los mensajes recientes primero dentro del tope, y recortado después de enmascarar. Se prueba
/// desde el orquestador hasta el cuerpo de la petición HTTP.
/// </summary>
public class TextoDeClasificacionCorreoIaTests
{
    private const int TopeDelTexto = 12_000;
    private static readonly DateTime Fecha = new(2026, 1, 1, 9, 0, 0, DateTimeKind.Utc);

    [Fact]
    public async Task La_relevancia_envia_la_peticion_de_arriba_sin_estilos_y_dentro_del_tope()
    {
        var historico = string.Concat(Enumerable.Repeat("<p>Condiciones comerciales anteriores.</p>", 500));
        var conversacion = Conversacion(
            "<html><head><style>.firma{color:red}</style></head><body><p>Necesitamos el alta de un centro.</p>"
            + $"<blockquote>{historico}</blockquote></body></html>");

        var texto = await TextoEnviadoPorRelevanciaAsync(conversacion);

        texto.Should().Contain("Necesitamos el alta de un centro.").And.NotContain("color:red").And.NotContain("<p>");
        texto.Length.Should().BeLessThanOrEqualTo(TopeDelTexto);
    }

    [Fact]
    public async Task La_relevancia_conserva_el_principio_de_cada_mensaje_y_prioriza_los_recientes()
    {
        var largo = string.Concat(Enumerable.Repeat("Texto citado sin novedad. ", 800));
        var conversacion = Conversacion($"<p>PETICION ANTIGUA</p><p>{largo}</p>", "<p>PETICION NUEVA</p>");

        var texto = await TextoEnviadoPorRelevanciaAsync(conversacion);

        texto.Should().Contain("PETICION ANTIGUA").And.Contain("PETICION NUEVA");
        texto.IndexOf("PETICION ANTIGUA", StringComparison.Ordinal)
            .Should().BeLessThan(texto.IndexOf("PETICION NUEVA", StringComparison.Ordinal), "el orden sigue siendo cronológico");
        texto.Length.Should().BeLessThanOrEqualTo(TopeDelTexto);
    }

    [Fact]
    public async Task La_relevancia_recorta_despues_de_enmascarar()
    {
        var conversacion = Conversacion(string.Concat(Enumerable.Repeat("12345678Z ", 3_000)));

        var texto = await TextoEnviadoPorRelevanciaAsync(conversacion);

        SinFecha(texto).Should().NotMatchRegex(@"\d{2}", "un documento partido por el recorte no lo reconoce el enmascarado");
        texto.Should().Contain("[DOC_1]");
        texto.Length.Should().BeLessThanOrEqualTo(TopeDelTexto);
    }

    [Fact]
    public async Task La_relevancia_comparte_los_marcadores_entre_mensajes_y_los_restaura_en_el_resumen()
    {
        const string respuesta = """{"content":[{"type":"text","text":"{\"esAccionableCae\":true,\"resumen\":\"Alta de [DOC_1] y [DOC_2]\",\"confianza\":80}"}],"stop_reason":"end_turn"}""";
        var captura = new Captura(respuesta);
        var repositorio = new ClasificacionesFalsas();

        await ProcesarRelevanciaAsync(
            Conversacion("Alta de 12345678Z", "Y de 87654321X, además de 12345678Z"), captura, repositorio);

        var enviado = TextoEntreMarcas(captura);
        Regex.Matches(enviado, @"\[DOC_\d\]").Select(m => m.Value).Distinct().Should().HaveCount(2);
        repositorio.Agregadas.Should().ContainSingle().Which.ResumenSugerido.Should()
            .Contain("12345678Z").And.Contain("87654321X");
    }

    [Fact]
    public async Task La_intencion_no_gasta_el_tope_en_estilos_ni_scripts()
    {
        var css = string.Concat(Enumerable.Repeat(".clase{color:red;margin:0} ", 800));
        var conversacion = Conversacion($"<style>{css}</style><script>var seguimiento = 1;</script><p>Coordinar acceso</p>");

        var texto = await TextoEnviadoPorIntencionAsync(conversacion);

        texto.Should().Contain("Coordinar acceso").And.NotContain("color:red").And.NotContain("seguimiento");
        texto.Length.Should().BeLessThanOrEqualTo(TopeDelTexto);
    }

    [Fact]
    public async Task La_intencion_recorta_despues_de_enmascarar()
    {
        var conversacion = Conversacion(string.Concat(Enumerable.Repeat("12345678Z ", 3_000)));

        var texto = await TextoEnviadoPorIntencionAsync(conversacion);

        texto.Should().NotMatchRegex(@"\d{2}", "un documento partido por el recorte no lo reconoce el enmascarado");
        texto.Should().Contain("[DOC_1]");
        texto.Length.Should().BeLessThanOrEqualTo(TopeDelTexto);
    }

    private static Conversacion Conversacion(params string[] cuerpos)
    {
        var conversacion = new Conversacion("Coordinación de acceso");
        conversacion.AsignarCliente(Guid.NewGuid());
        for (var i = 0; i < cuerpos.Length; i++)
            conversacion.AgregarMensaje(
                DireccionMensaje.Entrante, CanalConversacion.Correo, "cae@example.test", cuerpos[i], Fecha.AddMinutes(i));
        return conversacion;
    }

    private static string SinFecha(string texto) => texto.Replace("2026-01-01", string.Empty, StringComparison.Ordinal);

    private static async Task<string> TextoEnviadoPorRelevanciaAsync(Conversacion conversacion)
    {
        var captura = new Captura();
        await ProcesarRelevanciaAsync(conversacion, captura, new ClasificacionesFalsas());
        return TextoEntreMarcas(captura);
    }

    private static async Task ProcesarRelevanciaAsync(Conversacion conversacion, Captura captura, ClasificacionesFalsas repositorio)
    {
        using var http = new HttpClient(captura);
        var deteccion = new AnthropicDeteccionRelevanciaCaeService(
            http, Opciones(), NullLogger<AnthropicDeteccionRelevanciaCaeService>.Instance);
        await new RelevanciaCaeService(
                deteccion, repositorio, new InstruccionVigente(), new TenantPropietario(), NullLogger<RelevanciaCaeService>.Instance)
            .ProcesarAsync(conversacion);
    }

    private static async Task<string> TextoEnviadoPorIntencionAsync(Conversacion conversacion)
    {
        // El proveedor responde con error: basta con ver qué se le envió, sin llegar a resolver entidades.
        var captura = new Captura(estado: HttpStatusCode.InternalServerError);
        using var http = new HttpClient(captura);
        var deteccion = new AnthropicDeteccionIntencionCaeService(
            http, Opciones(), NullLogger<AnthropicDeteccionIntencionCaeService>.Instance);
        await new IntencionConversacionService(
                deteccion, new IntencionesFalsas(), new InstruccionVigente(), new TenantPropietario(),
                null!, null!, null!, null!, NullLogger<IntencionConversacionService>.Instance)
            .ProcesarAsync(conversacion);
        return TextoEntreMarcas(captura);
    }

    private static IOptions<AnthropicOptions> Opciones() => Options.Create(new AnthropicOptions { ApiKey = "prueba" });

    private static string TextoEntreMarcas(Captura captura)
    {
        captura.Cuerpo.Should().NotBeNull("la prueba necesita la petición al proveedor");
        using var json = JsonDocument.Parse(captura.Cuerpo!);
        var usuario = json.RootElement.GetProperty("messages")[0].GetProperty("content").GetString()!
            .Replace("\r\n", "\n", StringComparison.Ordinal);
        const string inicio = "<<<INICIO_DEL_CORREO>>>\n";
        const string fin = "\n<<<FIN_DEL_CORREO>>>";
        var desde = usuario.IndexOf(inicio, StringComparison.Ordinal) + inicio.Length;
        return usuario[desde..usuario.LastIndexOf(fin, StringComparison.Ordinal)];
    }

    private sealed class Captura(string? respuesta = null, HttpStatusCode estado = HttpStatusCode.OK) : HttpMessageHandler
    {
        private const string RespuestaPorDefecto = """{"content":[{"type":"text","text":"{\"esAccionableCae\":false,\"confianza\":0}"}],"stop_reason":"end_turn"}""";

        public string? Cuerpo { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Cuerpo = await request.Content!.ReadAsStringAsync(cancellationToken);
            return new HttpResponseMessage(estado) { Content = new StringContent(respuesta ?? RespuestaPorDefecto, Encoding.UTF8, "application/json") };
        }
    }

    private sealed class ClasificacionesFalsas : IClasificacionRelevanciaCaeRepository
    {
        public List<ClasificacionRelevanciaCae> Agregadas { get; } = [];

        public void Agregar(ClasificacionRelevanciaCae clasificacion) => Agregadas.Add(clasificacion);

        public Task<ClasificacionRelevanciaCae?> ObtenerPorConversacionIdAsync(Guid conversacionId, CancellationToken cancellationToken = default) =>
            Task.FromResult<ClasificacionRelevanciaCae?>(null);
    }

    private sealed class IntencionesFalsas : IIntencionConversacionRepository
    {
        public void Agregar(IntencionConversacion intencion) { }

        public Task<IntencionConversacion?> ObtenerPorConversacionIdAsync(Guid conversacionId, CancellationToken cancellationToken = default) =>
            Task.FromResult<IntencionConversacion?>(null);
    }

    private sealed class InstruccionVigente : IInstruccionTratamientoIaService
    {
        public Task<bool> EstaHabilitadaAsync(Guid tenantId, CancellationToken cancellationToken = default) => Task.FromResult(true);
    }

    private sealed class TenantPropietario : ITenantActual
    {
        public Guid? TenantId { get; } = Guid.NewGuid();
    }
}
