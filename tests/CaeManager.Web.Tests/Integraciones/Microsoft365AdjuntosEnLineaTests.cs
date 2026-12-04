using System.Net;
using System.Text;
using CaeManager.Application.Integraciones;
using CaeManager.Infrastructure.Integraciones;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace CaeManager.Web.Tests.Integraciones;

/// <summary>
/// La ingesta pide <c>isInline</c> y <c>contentId</c> de cada adjunto (propiedades del recurso attachment que ya se leía, sin
/// permisos nuevos) y las trae a <c>AdjuntoGraphDto</c>: con ellas, y con el cuerpo del mensaje, la ingesta decide qué imágenes
/// son en línea (una firma, una captura pegada) y la lista, el reparto y la lectura Vega en segundo plano las dejan fuera;
/// se siguen guardando. Sin red: un manejador anota la petición y responde con el mensaje fijado.
/// </summary>
public class Microsoft365AdjuntosEnLineaTests
{
    private static readonly BuzonGraph Propio = new("gestora@talveg.example", false);

    private sealed class RespuestaFijaHandler(string cuerpo, Func<string, bool>? rechazaConBadRequest = null) : HttpMessageHandler
    {
        public List<string> Urls { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var url = Uri.UnescapeDataString(request.RequestUri!.ToString());
            Urls.Add(url);
            return Task.FromResult(rechazaConBadRequest?.Invoke(url) == true
                ? new HttpResponseMessage(HttpStatusCode.BadRequest)
                {
                    Content = new StringContent("""{"error":{"code":"BadRequest"}}""", Encoding.UTF8, "application/json"),
                }
                : new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(cuerpo, Encoding.UTF8, "application/json"),
                });
        }
    }

    private const string AdjuntosConContentId =
        """[{"id":"a-1","name":"firma.png","contentType":"image/png","size":10,"isInline":true,"contentId":"firma001@01D9"}]""";

    private static Microsoft365GraphClient Cliente(HttpMessageHandler handler) =>
        new(new HttpClient(handler), Options.Create(new Microsoft365GraphOptions()), NullLogger<Microsoft365GraphClient>.Instance);

    private static string Mensaje(string adjuntos) =>
        """{"id":"mensaje-1","conversationId":"hilo-1","subject":"DNI","from":{"emailAddress":{"address":"remitente@tenant.com"}},"body":{"contentType":"html","content":"<p>hola</p>"},"receivedDateTime":"2026-11-30T10:00:00Z","hasAttachments":true,"attachments":"""
        + adjuntos + "}";

    [Fact]
    public async Task La_lectura_del_mensaje_pide_isInline_y_contentId_y_los_trae_en_cada_adjunto()
    {
        var handler = new RespuestaFijaHandler(Mensaje(
            """[{"id":"a-1","name":"firma.png","contentType":"image/png","size":10,"isInline":true,"contentId":"firma001@01D9"},{"id":"a-2","name":"informe.pdf","contentType":"application/pdf","size":20,"isInline":false,"contentId":null}]"""));

        var resultado = await Cliente(handler).ObtenerMensajeAsync("token", Propio, "mensaje-1", CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue();
        handler.Urls.Should().ContainSingle().Which
            .Should().Contain("$expand=attachments($select=id,name,contentType,size,isInline,microsoft.graph.fileAttachment/contentId)");
        resultado.Valor.Adjuntos.Should().HaveCount(2);
        var firma = resultado.Valor.Adjuntos.Single(a => a.AdjuntoExternoId == "a-1");
        firma.IsInline.Should().BeTrue();
        firma.ContentId.Should().Be("firma001@01D9");
        var informe = resultado.Valor.Adjuntos.Single(a => a.AdjuntoExternoId == "a-2");
        informe.IsInline.Should().BeFalse();
        informe.ContentId.Should().BeNull();
    }

    [Fact]
    public async Task Si_Graph_rechaza_el_nombre_cualificado_de_contentId_se_repite_con_el_nombre_sin_cualificar()
    {
        var handler = new RespuestaFijaHandler(Mensaje(AdjuntosConContentId), url => url.Contains("microsoft.graph.fileAttachment/contentId"));

        var resultado = await Cliente(handler).ObtenerMensajeAsync("token", Propio, "mensaje-1", CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue();
        handler.Urls.Should().HaveCount(2);
        handler.Urls[1].Should().Contain("$expand=attachments($select=id,name,contentType,size,isInline,contentId)");
        resultado.Valor.Adjuntos.Should().ContainSingle().Which.ContentId.Should().Be("firma001@01D9");
    }

    [Fact]
    public async Task Si_Graph_rechaza_contentId_en_el_select_la_lectura_sigue_sin_el_y_el_adjunto_cuenta()
    {
        // Peor caso de una propiedad mal pedida: no se pierde el correo, se pierde la capacidad de saber qué imagen es en línea.
        var handler = new RespuestaFijaHandler(
            Mensaje("""[{"id":"a-1","name":"firma.png","contentType":"image/png","size":10,"isInline":true}]"""),
            url => url.Contains("contentId"));

        var resultado = await Cliente(handler).ObtenerMensajeAsync("token", Propio, "mensaje-1", CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue();
        handler.Urls.Should().HaveCount(3);
        // El último nivel es exactamente el $select de antes de esta PR, sin isInline: sin contentId nada es en línea.
        handler.Urls[2].Should().Contain("$expand=attachments($select=id,name,contentType,size)");
        resultado.Valor.Adjuntos.Should().ContainSingle().Which.ContentId.Should().BeNull();
    }

    [Fact]
    public async Task Un_400_que_persiste_sin_contentId_sigue_siendo_un_error_de_la_API()
    {
        var handler = new RespuestaFijaHandler(Mensaje("[]"), _ => true);

        var resultado = await Cliente(handler).ObtenerMensajeAsync("token", Propio, "mensaje-1", CancellationToken.None);

        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Codigo.Should().Be("Integraciones.Microsoft365.ErrorApi");
        handler.Urls.Should().HaveCount(3);
    }

    [Theory]
    [InlineData(HttpStatusCode.Forbidden)]
    [InlineData(HttpStatusCode.NotFound)]
    [InlineData(HttpStatusCode.TooManyRequests)]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    public async Task Solo_un_400_repite_la_lectura_con_menos_campos_de_adjunto(HttpStatusCode estado)
    {
        // Repetir de inmediato un 429 o un 503 agravaría el límite de Graph: el reintento es solo para el $select rechazado.
        var peticiones = 0;
        var handler = new EstadoFijoHandler(estado, () => peticiones++);

        var resultado = await Cliente(handler).ObtenerMensajeAsync("token", Propio, "mensaje-1", CancellationToken.None);

        resultado.EsFallido.Should().BeTrue();
        peticiones.Should().Be(1);
    }

    private sealed class EstadoFijoHandler(HttpStatusCode estado, Action alPedir) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            alPedir();
            return Task.FromResult(new HttpResponseMessage(estado) { Content = new StringContent("{}", Encoding.UTF8, "application/json") });
        }
    }

    [Theory]
    [InlineData("""[{"id":"a-1","name":"informe.pdf","contentType":"application/pdf","size":20}]""")]
    [InlineData("""[{"id":"a-1","name":"informe.pdf","contentType":"application/pdf","size":20,"isInline":null}]""")]
    public async Task Sin_isInline_el_adjunto_cuenta_como_adjunto_normal(string adjuntos)
    {
        // Ante la duda, el archivo se ve en la lista y en el reparto: ocultarlo sin la marca podría esconder un adjunto real.
        var resultado = await Cliente(new RespuestaFijaHandler(Mensaje(adjuntos)))
            .ObtenerMensajeAsync("token", Propio, "mensaje-1", CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue();
        resultado.Valor.Adjuntos.Should().ContainSingle().Which.IsInline.Should().BeFalse();
    }
}
