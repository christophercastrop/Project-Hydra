using System.Net;
using System.Text;
using System.Text.Json;
using CaeManager.Application.Comunicaciones;
using CaeManager.Application.Integraciones;
using CaeManager.Domain.Common;
using CaeManager.Infrastructure.Integraciones;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace CaeManager.Web.Tests.Integraciones;

/// <summary>
/// A dónde sale una respuesta. El Graph de esta prueba se comporta como el real: /reply y createReply van a las direcciones del Reply-To
/// si las hay y, si no, a quien escribió. Sin red.
/// </summary>
public class Microsoft365DestinoDeLaRespuestaTests
{
    private const string Remitente = LecturaDelDestinoGraph.Remitente;
    private const string Otra = "buzon-comun@otra.example";

    private sealed class GraphQueRespondeAlReplyTo(params string?[] responderA) : HttpMessageHandler
    {
        private List<string> _para = [];
        private List<string> _copia = [];
        private readonly List<string> _alResponder = responderA.Length > 0 ? [.. responderA.Select(d => d ?? "")] : [Remitente];

        /// <summary>A quién ha salido un correo de verdad.</summary>
        public List<string> Entregados { get; } = [];
        public List<string> Llamadas { get; } = [];

        /// <summary>Graph acepta el cambio de destinatario y no lo aplica.</summary>
        public bool IgnoraElDestinatario { get; init; }

        /// <summary>Graph acepta el cambio y deja el borrador hacia otra dirección.</summary>
        public string? LoCambiaPor { get; init; }
        public string? CopiaQueAnade { get; init; }
        public string? CopiaOcultaQueAnade { get; init; }

        /// <summary>Exchange guarda la dirección principal de un buzón de la organización aunque se le dé un alias.</summary>
        public Dictionary<string, string> Principales { get; init; } = [];
        public HttpStatusCode EstadoLectura { get; init; } = HttpStatusCode.OK;
        public HttpStatusCode EstadoCambio { get; init; } = HttpStatusCode.OK;
        public HttpStatusCode EstadoCrear { get; init; } = HttpStatusCode.Created;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var final = request.RequestUri!.AbsolutePath.Split('/').Last();
            Llamadas.Add($"{request.Method} {final}");
            if (LecturaDelDestinoGraph.Es(request))
                return EstadoLectura == HttpStatusCode.OK ? LecturaDelDestinoGraph.Respuesta(responderA) : new HttpResponseMessage(EstadoLectura);

            switch (final)
            {
                case "reply":
                    Entregados.AddRange(_alResponder);
                    return new HttpResponseMessage(HttpStatusCode.Accepted);
                case "createReply":
                    if (EstadoCrear != HttpStatusCode.Created) return new HttpResponseMessage(EstadoCrear);
                    _para = [.. _alResponder];
                    return Json(new { id = "borrador-1", conversationId = "c1" });
                case "send":
                    Entregados.AddRange([.. _para, .. _copia]);
                    return new HttpResponseMessage(HttpStatusCode.Accepted);
            }

            if (request.Method == HttpMethod.Patch)
            {
                if (EstadoCambio != HttpStatusCode.OK) return new HttpResponseMessage(EstadoCambio);
                var cuerpo = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken)).RootElement;
                if (!IgnoraElDestinatario) _para = LoCambiaPor is null ? Leer(cuerpo, "toRecipients") : [LoCambiaPor];
                _copia = CopiaQueAnade is null ? Leer(cuerpo, "ccRecipients") : [CopiaQueAnade];
                return Json(new { id = "borrador-1" });
            }

            return request.Method == HttpMethod.Get
                ? Json(new
                {
                    toRecipients = _para.Select(d => Direccion(Principales.GetValueOrDefault(d, d))),
                    ccRecipients = _copia.Select(Direccion),
                    bccRecipients = CopiaOcultaQueAnade is null ? [] : new[] { Direccion(CopiaOcultaQueAnade) },
                    internetMessageHeaders = new[] { new { name = OrigenContenidoEnvio.NombreCabecera, value = OrigenContenidoEnvio.ValorCabeceraIaRevisada } },
                })
                : new HttpResponseMessage(HttpStatusCode.NoContent);
        }

        private static List<string> Leer(JsonElement cuerpo, string campo) =>
            cuerpo.GetProperty(campo).EnumerateArray().Select(d => d.GetProperty("emailAddress").GetProperty("address").GetString()!).ToList();

        private static object Direccion(string direccion) => new { emailAddress = new { address = direccion } };

        private static HttpResponseMessage Json(object cuerpo) =>
            new(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(cuerpo), Encoding.UTF8, "application/json") };
    }

    private static Task<Result<string?>> ResponderAsync(
        GraphQueRespondeAlReplyTo graph, DestinoRespuesta destino, bool marca = false, bool compartido = false,
        Func<CancellationToken, Task<bool>>? puerta = null) =>
        new Microsoft365GraphClient(
                new HttpClient(graph), Options.Create(new Microsoft365GraphOptions()), NullLogger<Microsoft365GraphClient>.Instance)
            .EnviarRespuestaAsync(
                "token", new BuzonGraph("buzon@tenant.example", compartido), "origen-1", destino, "<p>Hola</p>",
                [new AdjuntoParaEnviarDto("a.pdf", "application/pdf", [1])], CancellationToken.None, marca, puerta);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Sin_otra_direccion_sale_a_quien_escribio(bool marca)
    {
        var graph = new GraphQueRespondeAlReplyTo();

        (await ResponderAsync(graph, new DestinoRespuesta(Remitente), marca)).EsExitoso.Should().BeTrue();

        graph.Entregados.Should().Equal(Remitente);
    }

    [Fact]
    public async Task Un_ReplyTo_que_repite_al_remitente_no_es_otra_direccion_y_va_por_reply()
    {
        var graph = new GraphQueRespondeAlReplyTo(Remitente.ToUpperInvariant());

        (await ResponderAsync(graph, new DestinoRespuesta(Remitente))).EsExitoso.Should().BeTrue();

        graph.Llamadas.Should().Equal("GET origen-1", "POST reply");
    }

    [Theory]
    [InlineData(Remitente, false)]
    [InlineData(Remitente, true)]
    [InlineData(Otra, false)]
    [InlineData(Otra, true)]
    public async Task Si_pide_otra_direccion_y_no_se_ha_avisado_no_sale_nada(string direccion, bool marca)
    {
        var graph = new GraphQueRespondeAlReplyTo(Otra);

        var resultado = await ResponderAsync(graph, new DestinoRespuesta(direccion), marca);

        resultado.Error.Should().Be(DireccionesDeRespuesta.PideOtraDireccion);
        graph.Entregados.Should().BeEmpty();
        graph.Llamadas.Should().Equal("GET origen-1");
    }

    [Theory]
    [InlineData(Remitente, false)]
    [InlineData(Remitente, true)]
    [InlineData(Otra, false)]
    [InlineData(Otra, true)]
    public async Task Avisado_sale_solo_a_la_direccion_elegida(string direccion, bool marca)
    {
        var graph = new GraphQueRespondeAlReplyTo(Otra, "tercera@otra.example");

        (await ResponderAsync(graph, new DestinoRespuesta(direccion, OtraDireccionVista: true), marca)).EsExitoso.Should().BeTrue();

        graph.Entregados.Should().Equal(direccion);
    }

    [Fact]
    public async Task Una_direccion_que_no_es_del_correo_no_se_usa()
    {
        var graph = new GraphQueRespondeAlReplyTo(Otra);

        var resultado = await ResponderAsync(graph, new DestinoRespuesta("ajena@tercero.example", OtraDireccionVista: true));

        resultado.Error.Should().Be(DireccionesDeRespuesta.DestinatarioAjeno);
        graph.Llamadas.Should().Equal("GET origen-1");
    }

    [Fact]
    public async Task Si_no_se_puede_leer_a_quien_se_responde_no_sale_nada()
    {
        var graph = new GraphQueRespondeAlReplyTo(Otra) { EstadoLectura = HttpStatusCode.InternalServerError };

        (await ResponderAsync(graph, new DestinoRespuesta(Remitente, OtraDireccionVista: true))).EsFallido.Should().BeTrue();

        graph.Llamadas.Should().Equal("GET origen-1");
    }

    public static TheoryData<string> BorradoresQueNoCumplen => ["ignora", "copia", "copia oculta", "rechaza"];

    /// <summary>Que Graph conteste bien no demuestra que haya cambiado el destinatario: se mira el borrador, y si no cumple se borra.</summary>
    [Theory]
    [MemberData(nameof(BorradoresQueNoCumplen))]
    public async Task Un_borrador_que_no_va_solo_a_la_direccion_elegida_no_sale_y_se_borra(string caso)
    {
        var graph = new GraphQueRespondeAlReplyTo(Otra)
        {
            IgnoraElDestinatario = caso == "ignora",
            CopiaQueAnade = caso == "copia" ? Otra : null,
            CopiaOcultaQueAnade = caso == "copia oculta" ? Otra : null,
            EstadoCambio = caso == "rechaza" ? HttpStatusCode.BadRequest : HttpStatusCode.OK,
        };

        (await ResponderAsync(graph, new DestinoRespuesta(Remitente, OtraDireccionVista: true))).EsFallido.Should().BeTrue();

        graph.Entregados.Should().BeEmpty();
        graph.Llamadas.Should().EndWith("DELETE borrador-1");
    }

    /// <summary>Leer a quién se responde es otra llamada: la conexión puede dejar de valer mientras tanto.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task La_puerta_se_comprueba_despues_de_leer_a_quien_se_responde(bool otraDireccion)
    {
        var graph = otraDireccion ? new GraphQueRespondeAlReplyTo(Otra) : new GraphQueRespondeAlReplyTo();

        var resultado = await ResponderAsync(
            graph, new DestinoRespuesta(Remitente, otraDireccion), puerta: _ => Task.FromResult(!graph.Llamadas.Contains("GET origen-1")));

        resultado.Error.Codigo.Should().Be(ErroresBuzonSinVerificar.Codigo);
        graph.Entregados.Should().BeEmpty();
    }

    /// <summary>Crear el borrador pide Mail.ReadWrite, y un buzón conectado solo tiene Mail.Read y Mail.Send.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Sin_permiso_para_elegir_direccion_lo_dice_y_no_sale_a_la_otra(bool compartido)
    {
        var graph = new GraphQueRespondeAlReplyTo(Otra) { EstadoCrear = HttpStatusCode.Forbidden };

        var resultado = await ResponderAsync(graph, new DestinoRespuesta(Remitente, OtraDireccionVista: true), compartido: compartido);

        resultado.Error.Codigo.Should().Be(CodigosErrorMicrosoft365.SinPermisoEscritura);
        resultado.Error.Mensaje.Should().Contain($"Puedes responder a {Otra}");
        graph.Entregados.Should().BeEmpty();
    }

    [Fact]
    public async Task Sin_permiso_y_con_varias_direcciones_no_se_ofrece_una_a_la_que_tampoco_se_podria()
    {
        var graph = new GraphQueRespondeAlReplyTo(Otra, "tercera@otra.example") { EstadoCrear = HttpStatusCode.Forbidden };

        var resultado = await ResponderAsync(graph, new DestinoRespuesta(Otra, OtraDireccionVista: true));

        resultado.Error.Codigo.Should().Be(CodigosErrorMicrosoft365.SinPermisoEscritura);
        resultado.Error.Mensaje.Should().Contain("desde Outlook").And.NotContain("Puedes responder a");
    }

    /// <summary>Lo que hoy sale con Mail.Send sigue saliendo: al remitente si no pide otra, y a la única que pide si se elige.</summary>
    [Theory]
    [InlineData(null, Remitente)]
    [InlineData(Remitente, Remitente)]
    [InlineData(Otra, Otra)]
    public async Task Sin_permiso_de_escritura_se_sigue_respondiendo_a_donde_responde_Graph(string? pide, string destino)
    {
        var graph = pide is null
            ? new GraphQueRespondeAlReplyTo { EstadoCrear = HttpStatusCode.Forbidden }
            : new GraphQueRespondeAlReplyTo(pide) { EstadoCrear = HttpStatusCode.Forbidden };

        (await ResponderAsync(graph, new DestinoRespuesta(destino, OtraDireccionVista: destino == Otra))).EsExitoso.Should().BeTrue();

        graph.Llamadas.Should().Equal("GET origen-1", "POST reply");
        graph.Entregados.Should().Equal(destino);
    }

    public static TheoryData<string?[]> ReplyToSinDireccion => [[""], [null], [Remitente, ""], [Otra, null]];

    /// <summary>No saber a dónde pide la respuesta no es lo mismo que no pedirla en otro sitio.</summary>
    [Theory]
    [MemberData(nameof(ReplyToSinDireccion))]
    public async Task Una_direccion_que_no_se_puede_leer_se_avisa_y_nunca_va_por_reply(string?[] responderA)
    {
        foreach (var marca in new[] { false, true })
        {
            var sinAvisar = new GraphQueRespondeAlReplyTo(responderA);
            (await ResponderAsync(sinAvisar, new DestinoRespuesta(Remitente), marca)).Error.Should().Be(DireccionesDeRespuesta.PideOtraDireccion);
            sinAvisar.Llamadas.Should().Equal("GET origen-1");

            var avisado = new GraphQueRespondeAlReplyTo(responderA);
            (await ResponderAsync(avisado, new DestinoRespuesta(Remitente, OtraDireccionVista: true), marca)).EsExitoso.Should().BeTrue();
            avisado.Llamadas.Should().NotContain("POST reply");
            avisado.Entregados.Should().Equal(Remitente);
        }
    }

    /// <summary>Quien escribe desde un alias de la propia organización: Exchange devuelve su dirección principal, y es el mismo buzón.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Un_alias_que_Exchange_devuelve_como_direccion_principal_no_bloquea_la_respuesta(bool pideOtra)
    {
        var principales = new Dictionary<string, string> { [Remitente] = "principal@empresa.example" };
        var graph = pideOtra
            ? new GraphQueRespondeAlReplyTo(Otra) { Principales = principales }
            : new GraphQueRespondeAlReplyTo { Principales = principales };

        (await ResponderAsync(graph, new DestinoRespuesta(Remitente, pideOtra), marca: !pideOtra)).EsExitoso.Should().BeTrue();

        graph.Entregados.Should().Equal(Remitente);
    }

    /// <summary>El alias es de la otra dirección y el cambio se ignoró: el borrador sigue yendo a ella aunque no se llame igual.</summary>
    [Fact]
    public async Task Un_alias_no_disimula_que_el_cambio_de_destinatario_se_ignoro()
    {
        var graph = new GraphQueRespondeAlReplyTo(Otra)
        {
            IgnoraElDestinatario = true,
            Principales = new Dictionary<string, string> { [Otra] = "principal@otra.example" },
        };

        (await ResponderAsync(graph, new DestinoRespuesta(Remitente, OtraDireccionVista: true))).EsFallido.Should().BeTrue();

        graph.Entregados.Should().BeEmpty();
        graph.Llamadas.Should().EndWith("DELETE borrador-1");
    }

    /// <summary>Que haya cambiado no basta: si acaba en otra de las que pide el correo, no es un alias de la elegida.</summary>
    [Fact]
    public async Task Un_borrador_que_acaba_en_otra_de_las_direcciones_pedidas_no_sale()
    {
        const string tercera = "tercera@otra.example";
        var graph = new GraphQueRespondeAlReplyTo(Otra, tercera) { LoCambiaPor = tercera };

        (await ResponderAsync(graph, new DestinoRespuesta(Remitente, OtraDireccionVista: true))).EsFallido.Should().BeTrue();

        graph.Entregados.Should().BeEmpty();
        graph.Llamadas.Should().EndWith("DELETE borrador-1");
    }
}
