using CaeManager.Application.DocumentosIa;
using System.Net;
using System.Text;
using System.Text.Json;
using CaeManager.Application.Common;
using CaeManager.Application.DocumentosIa.Common;
using CaeManager.Domain.Common;
using CaeManager.Infrastructure.AsistenteIa;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace CaeManager.Web.Tests.Integraciones;

/// <summary>
/// La API de Anthropic responde HTTP 200 también cuando no completa la
/// respuesta: <c>stop_reason: "refusal"</c> si el modelo declina y
/// <c>"max_tokens"</c> si la respuesta se corta. Estas pruebas fijan que las
/// rutas de extracción no dan por buena una respuesta así —una transcripción a
/// medias pasaría por el documento entero— y la forma de la solicitud que sale
/// (modelo, tope y esfuerzo, con el ajuste propio de cada ruta).
/// </summary>
public sealed class AnthropicParadaRespuestaTests
{
    private static readonly IOptions<AnthropicOptions> Opciones =
        Options.Create(new AnthropicOptions { ApiKey = "sk-ant-de-prueba" });

    /// <summary>
    /// Qué fallos de los dos lectores de documentos se dan por no cobrados. Un 5xx o un 408 pueden llegar con el trabajo hecho:
    /// si pasaran por gratis, un archivo que siempre los provoca se podría leer sin límite.
    /// </summary>
    [Theory]
    [InlineData(HttpStatusCode.TooManyRequests, true)]
    [InlineData(HttpStatusCode.BadRequest, true)]
    [InlineData(HttpStatusCode.Unauthorized, true)]
    [InlineData(HttpStatusCode.RequestEntityTooLarge, true)]
    [InlineData(HttpStatusCode.RequestTimeout, false)]
    [InlineData(HttpStatusCode.InternalServerError, false)]
    [InlineData((HttpStatusCode)529, false)]
    [InlineData(null, true)]
    public async Task Solo_lo_que_el_proveedor_no_proceso_consta_como_no_cobrado(HttpStatusCode? estado, bool sinCobro)
    {
        // Sin estado: el circuito está abierto y la petición no sale.
        HttpClient Cliente() => new(new ManejadorDeFallo(estado));

        var lectura = await new AnthropicDocumentAIProvider(Cliente(), Opciones, NullLogger<AnthropicDocumentAIProvider>.Instance)
            .ExtraerTextoAsync([1, 2, 3], "documento.pdf");
        var listado = await new AnthropicExtraccionTrabajadoresIaService(Cliente(), Opciones, NullLogger<AnthropicExtraccionTrabajadoresIaService>.Instance)
            .LeerAsync([1, 2, 3]);

        FallosIaSinCobro.Es(lectura.Error).Should().Be(sinCobro);
        FallosIaSinCobro.Es(listado.Resultado.Error).Should().Be(sinCobro);
    }

    private sealed class ManejadorDeFallo(HttpStatusCode? estado) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            estado is { } codigo ? Task.FromResult(new HttpResponseMessage(codigo)) : throw new Polly.CircuitBreaker.BrokenCircuitException();
    }

    [Fact]
    public async Task Ocr_cortado_por_el_tope_de_tokens_falla_en_vez_de_devolver_la_transcripcion_a_medias()
    {
        var manejador = new ManejadorFijo(Respuesta("max_tokens", "Primera mitad del documento"));
        var proveedor = new AnthropicDocumentAIProvider(new HttpClient(manejador), Opciones, NullLogger<AnthropicDocumentAIProvider>.Instance);

        var resultado = await proveedor.ExtraerTextoAsync([1, 2, 3], "documento.pdf");

        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Codigo.Should().Be("DocumentAIProvider.RespuestaIncompleta");
    }

    [Fact]
    public async Task Extraccion_estructurada_truncada_no_acepta_un_json_aparentemente_completo()
    {
        var manejador = new ManejadorFijo(Respuesta("max_tokens", """{"tipoDetectado":"Certificado","campos":{},"confianzaGeneral":99}"""));
        var proveedor = new AnthropicDocumentAIProvider(new HttpClient(manejador), Opciones, NullLogger<AnthropicDocumentAIProvider>.Instance);
        var resultado = await proveedor.ExtraerEstructuradoAsync("Texto", "Certificado");
        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Codigo.Should().Be("DocumentAIProvider.RespuestaIncompleta");
    }

    /// <summary>
    /// Lo que se cobró se comunica aunque no haya resultado. Sin tokens declarados no se conoce el coste, y un cero diría que
    /// la lectura salió gratis: no se comunica nada.
    /// </summary>
    [Theory]
    [InlineData(false, "max_tokens", "a medias", true, 1)]
    [InlineData(false, "end_turn", " ", true, 1)]
    [InlineData(false, "end_turn", "Texto completo", false, 0)]
    [InlineData(true, "max_tokens", "{", true, 1)]
    [InlineData(true, "end_turn", " ", true, 1)]
    [InlineData(true, "end_turn", "sin objeto", true, 1)]
    [InlineData(true, "end_turn", """{"campos": 3}""", true, 1)]
    [InlineData(true, "end_turn", """{"tipoDetectado":"Certificado","campos":{},"confianzaGeneral":99}""", false, 0)]
    public async Task El_coste_de_una_respuesta_que_no_sirve_se_comunica_una_vez(
        bool estructurada, string motivoParada, string texto, bool falla, int avisos)
    {
        async Task<(bool Fallido, List<decimal> Cobros)> Leer(string cuerpo)
        {
            var cobros = new List<decimal>();
            var proveedor = new AnthropicDocumentAIProvider(new HttpClient(new ManejadorFijo(cuerpo)), Opciones, NullLogger<AnthropicDocumentAIProvider>.Instance);
            var fallido = estructurada
                ? (await proveedor.ExtraerEstructuradoAsync("Texto", "Certificado", default, cobros.Add)).EsFallido
                : (await proveedor.ExtraerTextoAsync([1, 2, 3], "documento.pdf", default, cobros.Add)).EsFallido;
            return (fallido, cobros);
        }

        var conUso = Respuesta(motivoParada, texto);
        var (fallido, cobros) = await Leer(conUso);
        fallido.Should().Be(falla);
        cobros.Should().Equal(Enumerable.Repeat(Opciones.Value.CosteEstimado(10, 5), avisos));

        var (_, sinUso) = await Leer(conUso.Replace("\"usage\"", "\"otro\""));
        sinUso.Should().BeEmpty();
    }

    [Fact]
    public async Task Ocr_terminado_devuelve_la_transcripcion()
    {
        var manejador = new ManejadorFijo(Respuesta("end_turn", "Texto completo del documento"));
        var proveedor = new AnthropicDocumentAIProvider(new HttpClient(manejador), Opciones, NullLogger<AnthropicDocumentAIProvider>.Instance);

        var resultado = await proveedor.ExtraerTextoAsync([1, 2, 3], "documento.pdf");

        resultado.EsExitoso.Should().BeTrue();
        resultado.Valor.Texto.Should().Be("Texto completo del documento");
    }

    [Theory]
    [InlineData("""{"content":[{"type":"text","text":""}],"stop_reason":"end_turn"}""")]
    [InlineData("""{"content":[],"stop_reason":"end_turn"}""")]
    public async Task Ocr_de_una_pagina_en_blanco_terminado_con_normalidad_es_un_texto_vacio(string cuerpo)
    {
        var proveedor = new AnthropicDocumentAIProvider(new HttpClient(new ManejadorFijo(cuerpo)), Opciones, NullLogger<AnthropicDocumentAIProvider>.Instance);

        var resultado = await proveedor.ExtraerTextoAsync([1, 2, 3], "documento.pdf");

        resultado.EsExitoso.Should().BeTrue();
        resultado.Valor.Texto.Should().BeEmpty();
    }

    /// <summary>El vacío solo vale al leer texto: ni al estructurar, ni sin motivo de parada, ni con uno que no sea el fin de turno.</summary>
    [Theory]
    [InlineData(true, """{"content":[],"stop_reason":"end_turn"}""")]
    [InlineData(false, """{"content":[]}""")]
    [InlineData(false, """{"content":[{"type":"text"}],"stop_reason":"end_turn"}""")]
    [InlineData(false, """{"content":[{"type":"otro"}],"stop_reason":"end_turn"}""")]
    [InlineData(false, """{"content":[],"stop_reason":"refusal"}""")]
    [InlineData(false, """{"content":[],"stop_reason":"max_tokens"}""")]
    public async Task Fuera_de_una_lectura_de_texto_terminada_una_respuesta_vacia_sigue_siendo_un_fallo(bool estructurada, string cuerpo)
    {
        var proveedor = new AnthropicDocumentAIProvider(new HttpClient(new ManejadorFijo(cuerpo)), Opciones, NullLogger<AnthropicDocumentAIProvider>.Instance);

        var fallido = estructurada
            ? (await proveedor.ExtraerEstructuradoAsync("texto", "Reconocimiento médico")).EsFallido
            : (await proveedor.ExtraerTextoAsync([1, 2, 3], "documento.pdf")).EsFallido;

        fallido.Should().BeTrue();
    }

    [Fact]
    public async Task Clasificacion_declinada_por_el_modelo_falla_con_codigo_propio()
    {
        var manejador = new ManejadorFijo("""{"content":[],"stop_reason":"refusal"}""");
        var servicio = new AnthropicDeteccionRelevanciaCaeService(new HttpClient(manejador), Opciones, NullLogger<AnthropicDeteccionRelevanciaCaeService>.Instance);

        var resultado = await servicio.DetectarAsync([new(string.Empty, "Conversación de prueba")]);

        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Codigo.Should().Be("DeteccionRelevanciaCae.RespuestaIncompleta");
    }

    [Fact]
    public async Task Clasificacion_con_json_cortado_por_el_tope_falla_como_incompleta_y_no_como_invalida()
    {
        var manejador = new ManejadorFijo(Respuesta("max_tokens", """{"esAccionableCae": true, "resumen": "Piden el alta del"""));
        var servicio = new AnthropicDeteccionRelevanciaCaeService(new HttpClient(manejador), Opciones, NullLogger<AnthropicDeteccionRelevanciaCaeService>.Instance);

        var resultado = await servicio.DetectarAsync([new(string.Empty, "Conversación de prueba")]);

        resultado.Error.Codigo.Should().Be("DeteccionRelevanciaCae.RespuestaIncompleta");
    }

    [Fact]
    public async Task Chat_declinado_por_el_modelo_falla_como_rechazo()
    {
        var manejador = new ManejadorFijo("""{"content":[],"stop_reason":"refusal"}""");
        var servicio = new AnthropicAsistenteIaService(new HttpClient(manejador), Opciones, NullLogger<AnthropicAsistenteIaService>.Instance);

        var resultado = await servicio.PreguntarAsync([new MensajeChatDto(RolMensajeChat.Usuario, "Pregunta")], CancellationToken.None);

        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Codigo.Should().Be("AsistenteIa.RespuestaRechazada");
    }

    [Fact]
    public async Task Chat_cortado_por_el_tope_entrega_el_texto_que_hay()
    {
        var manejador = new ManejadorFijo(Respuesta("max_tokens", "Respuesta larga que se quedó sin"));
        var servicio = new AnthropicAsistenteIaService(new HttpClient(manejador), Opciones, NullLogger<AnthropicAsistenteIaService>.Instance);

        var resultado = await servicio.PreguntarAsync([new MensajeChatDto(RolMensajeChat.Usuario, "Pregunta")], CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue();
        resultado.Valor.Should().Be("Respuesta larga que se quedó sin");
    }

    [Fact]
    public async Task Sin_ajuste_propio_la_ruta_envia_el_modelo_y_el_tope_generales()
    {
        var manejador = new ManejadorFijo(Respuesta("end_turn", """{"esAccionableCae": false, "resumen": "Sin gestión", "confianza": 90}"""));
        var servicio = new AnthropicDeteccionRelevanciaCaeService(new HttpClient(manejador), Opciones, NullLogger<AnthropicDeteccionRelevanciaCaeService>.Instance);

        await servicio.DetectarAsync([new(string.Empty, "Conversación de prueba")]);

        using var solicitud = JsonDocument.Parse(manejador.CuerpoRecibido!);
        solicitud.RootElement.GetProperty("model").GetString().Should().Be("claude-sonnet-5");
        solicitud.RootElement.GetProperty("max_tokens").GetInt32().Should().Be(16000);
    }

    /// <summary>
    /// Sin esfuerzo configurado, ninguna ruta envía <c>output_config</c>: la
    /// solicitud es la de antes de existir el ajuste y la API aplica el nivel
    /// por omisión del modelo.
    /// </summary>
    [Theory]
    [MemberData(nameof(TodasLasRutas))]
    public async Task Sin_esfuerzo_configurado_la_solicitud_no_lleva_output_config(string ruta)
    {
        var manejador = new ManejadorFijo(Respuesta("end_turn", "{}"));

        await LlamarAsync(ruta, manejador);

        using var solicitud = JsonDocument.Parse(manejador.CuerpoRecibido!);
        solicitud.RootElement.TryGetProperty("output_config", out _).Should().BeFalse();
    }

    /// <summary>
    /// Una variable de entorno vacía o con espacios cuenta como no fijada: no
    /// debe salir como <c>effort: " "</c>, que la API rechazaría.
    /// </summary>
    [Theory]
    [MemberData(nameof(TodasLasRutas))]
    public async Task Un_esfuerzo_en_blanco_general_y_de_la_ruta_cuenta_como_no_configurado(string ruta)
    {
        var opciones = Options.Create(new AnthropicOptions
        {
            ApiKey = "sk-ant-de-prueba",
            Esfuerzo = "  ",
            Rutas = { [ruta] = new RutaAnthropicOptions { Esfuerzo = " " } },
        });
        var manejador = new ManejadorFijo(Respuesta("end_turn", "{}"));

        await LlamarAsync(ruta, manejador, opciones);

        using var solicitud = JsonDocument.Parse(manejador.CuerpoRecibido!);
        solicitud.RootElement.TryGetProperty("output_config", out _).Should().BeFalse();
    }

    /// <summary>
    /// La API rechaza con 400 («Extra inputs are not permitted») un bloque de
    /// contenido que lleve un miembro que no es de su tipo, aunque valga
    /// <c>null</c>: un bloque <c>document</c> con <c>"text": null</c> o un
    /// bloque <c>text</c> con <c>"source": null</c>. Se mira la solicitud que el
    /// servicio envía de verdad, no un JSON escrito a mano.
    /// </summary>
    [Theory]
    [MemberData(nameof(TodasLasRutas))]
    public async Task Ninguna_ruta_envia_un_miembro_nulo_en_la_solicitud(string ruta)
    {
        var manejador = new ManejadorFijo(Respuesta("end_turn", "{}"));

        await LlamarAsync(ruta, manejador);

        using var solicitud = JsonDocument.Parse(manejador.CuerpoRecibido!);
        MiembrosNulos(solicitud.RootElement, "$").Should().BeEmpty();
    }

    [Fact]
    public async Task El_Ocr_de_una_imagen_tampoco_envia_un_miembro_nulo_y_manda_el_bloque_de_imagen()
    {
        var manejador = new ManejadorFijo(Respuesta("end_turn", "Texto"));
        var proveedor = new AnthropicDocumentAIProvider(new HttpClient(manejador), Opciones, NullLogger<AnthropicDocumentAIProvider>.Instance);

        await proveedor.ExtraerTextoAsync([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A], "escaneo.png");

        using var solicitud = JsonDocument.Parse(manejador.CuerpoRecibido!);
        MiembrosNulos(solicitud.RootElement, "$").Should().BeEmpty();
        var bloques = solicitud.RootElement.GetProperty("messages")[0].GetProperty("content");
        bloques[0].GetProperty("type").GetString().Should().Be("image");
        bloques[0].GetProperty("source").GetProperty("media_type").GetString().Should().Be("image/png");
        bloques[0].GetProperty("source").GetProperty("data").GetString().Should().NotBeNullOrEmpty();
        bloques[1].GetProperty("text").GetString().Should().NotBeNullOrEmpty();
    }

    private static IEnumerable<string> MiembrosNulos(JsonElement elemento, string ruta) => elemento.ValueKind switch
    {
        JsonValueKind.Object => elemento.EnumerateObject().SelectMany(p =>
            p.Value.ValueKind == JsonValueKind.Null ? [$"{ruta}.{p.Name}"] : MiembrosNulos(p.Value, $"{ruta}.{p.Name}")),
        JsonValueKind.Array => elemento.EnumerateArray().SelectMany((hijo, indice) => MiembrosNulos(hijo, $"{ruta}[{indice}]")),
        _ => [],
    };

    [Theory]
    [MemberData(nameof(TodasLasRutas))]
    public async Task Con_el_esfuerzo_general_configurado_toda_ruta_lo_envia(string ruta)
    {
        var opciones = Options.Create(new AnthropicOptions { ApiKey = "sk-ant-de-prueba", Esfuerzo = "medium" });
        var manejador = new ManejadorFijo(Respuesta("end_turn", "{}"));

        await LlamarAsync(ruta, manejador, opciones);

        using var solicitud = JsonDocument.Parse(manejador.CuerpoRecibido!);
        solicitud.RootElement.GetProperty("output_config").GetProperty("effort").GetString().Should().Be("medium");
    }

    public static TheoryData<string> TodasLasRutas => new()
    {
        RutasAnthropic.Asistente, RutasAnthropic.RelevanciaCae, RutasAnthropic.VisitaCorreo, RutasAnthropic.GestionCorreo,
        RutasAnthropic.Trabajadores, RutasAnthropic.Ocr, RutasAnthropic.ExtraccionEstructurada,
    };

    [Fact]
    public async Task El_chat_envia_el_modelo_y_el_esfuerzo_de_su_ruta()
    {
        var opciones = OpcionesConRutaPropia(RutasAnthropic.Asistente);
        var manejador = new ManejadorFijo(Respuesta("end_turn", "Respuesta"));
        var servicio = new AnthropicAsistenteIaService(new HttpClient(manejador), opciones, NullLogger<AnthropicAsistenteIaService>.Instance);

        await servicio.PreguntarAsync([new MensajeChatDto(RolMensajeChat.Usuario, "Pregunta")], CancellationToken.None);

        using var solicitud = JsonDocument.Parse(manejador.CuerpoRecibido!);
        solicitud.RootElement.GetProperty("model").GetString().Should().Be("modelo-de-la-ruta");
        solicitud.RootElement.GetProperty("output_config").GetProperty("effort").GetString().Should().Be("max");
    }

    /// <summary>
    /// Las cinco rutas de clasificación y extracción, cada una con el código
    /// de error que le corresponde: quitar la comprobación de
    /// <c>stop_reason</c> en cualquiera de ellas pone una fila en rojo.
    /// </summary>
    public static TheoryData<string, string> RutasDeExtraccion => new()
    {
        { RutasAnthropic.RelevanciaCae, "DeteccionRelevanciaCae.RespuestaIncompleta" },
        { RutasAnthropic.VisitaCorreo, "DeteccionVisitaCorreo.RespuestaIncompleta" },
        { RutasAnthropic.GestionCorreo, "DeteccionGestionCorreo.RespuestaIncompleta" },
        { RutasAnthropic.Trabajadores, "ExtraccionTrabajadores.RespuestaIncompleta" },
        { RutasAnthropic.Ocr, "DocumentAIProvider.RespuestaIncompleta" },
        { RutasAnthropic.ExtraccionEstructurada, "DocumentAIProvider.RespuestaIncompleta" },
    };

    [Theory]
    [MemberData(nameof(RutasDeExtraccion))]
    public async Task Cada_ruta_de_extraccion_falla_como_incompleta_ante_un_rechazo(string ruta, string codigoEsperado)
    {
        var manejador = new ManejadorFijo("""{"content":[],"stop_reason":"refusal"}""");

        var error = await LlamarAsync(ruta, manejador);

        error!.Codigo.Should().Be(codigoEsperado);
    }

    [Theory]
    [MemberData(nameof(RutasDeExtraccion))]
    public async Task Cada_ruta_de_extraccion_falla_como_incompleta_ante_un_motivo_de_parada_que_no_es_fin_normal(string ruta, string codigoEsperado)
    {
        var manejador = new ManejadorFijo(Respuesta("model_context_window_exceeded", """{"esAccionableCae": true}"""));

        var error = await LlamarAsync(ruta, manejador);

        error!.Codigo.Should().Be(codigoEsperado);
    }

    [Theory]
    [MemberData(nameof(RutasDeExtraccion))]
    public async Task Cada_ruta_de_extraccion_envia_el_modelo_y_el_esfuerzo_de_su_propia_clave(string ruta, string codigoEsperado)
    {
        _ = codigoEsperado;
        var manejador = new ManejadorFijo(Respuesta("end_turn", "{}"));

        await LlamarAsync(ruta, manejador, OpcionesConRutaPropia(ruta));

        using var solicitud = JsonDocument.Parse(manejador.CuerpoRecibido!);
        solicitud.RootElement.GetProperty("model").GetString().Should().Be("modelo-de-la-ruta");
        solicitud.RootElement.GetProperty("output_config").GetProperty("effort").GetString().Should().Be("max");
    }

    [Theory]
    [MemberData(nameof(RutasDeExtraccion))]
    public async Task El_ajuste_de_otra_ruta_no_alcanza_a_esta(string ruta, string codigoEsperado)
    {
        _ = codigoEsperado;
        var manejador = new ManejadorFijo(Respuesta("end_turn", "{}"));

        await LlamarAsync(ruta, manejador, OpcionesConRutaPropia(RutasAnthropic.Asistente));

        using var solicitud = JsonDocument.Parse(manejador.CuerpoRecibido!);
        solicitud.RootElement.GetProperty("model").GetString().Should().Be("modelo-general");
        solicitud.RootElement.GetProperty("output_config").GetProperty("effort").GetString().Should().Be("low");
    }

    [Fact]
    public void Una_ruta_que_solo_fija_el_modelo_hereda_el_esfuerzo_general()
    {
        var opciones = new AnthropicOptions { Esfuerzo = "low" };
        opciones.Rutas[RutasAnthropic.Ocr] = new RutaAnthropicOptions { Modelo = "modelo-de-la-ruta" };

        opciones.Para(RutasAnthropic.Ocr).Should().Be(("modelo-de-la-ruta", "low"));
    }

    [Fact]
    public void El_ajuste_de_una_ruta_se_lee_de_la_configuracion_sin_distinguir_mayusculas_en_la_clave()
    {
        var configuracion = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Anthropic:Modelo"] = "modelo-general",
                ["Anthropic:Rutas:ocr:Modelo"] = "modelo-de-la-ruta",
                ["Anthropic:Rutas:ocr:Esfuerzo"] = "low",
            })
            .Build();

        var opciones = new AnthropicOptions();
        configuracion.GetSection(AnthropicOptions.SeccionConfiguracion).Bind(opciones);

        opciones.Para(RutasAnthropic.Ocr).Should().Be(("modelo-de-la-ruta", "low"));
        opciones.Para(RutasAnthropic.Trabajadores).Should().Be(("modelo-general", null));
    }

    private static IOptions<AnthropicOptions> OpcionesConRutaPropia(string ruta)
    {
        var opciones = new AnthropicOptions { ApiKey = "sk-ant-de-prueba", Modelo = "modelo-general", Esfuerzo = "low" };
        opciones.Rutas[ruta] = new RutaAnthropicOptions { Modelo = "modelo-de-la-ruta", Esfuerzo = "max" };
        return Options.Create(opciones);
    }

    [Theory]
    [InlineData("end_turn")]
    [InlineData("stop_sequence")]
    public async Task Un_fin_normal_no_se_trata_como_incompleto(string motivoParada)
    {
        var manejador = new ManejadorFijo(Respuesta(motivoParada, """{"esAccionableCae": false, "resumen": "Sin gestión", "confianza": 90}"""));

        var error = await LlamarAsync(RutasAnthropic.RelevanciaCae, manejador);

        error.Should().BeNull();
    }

    /// <summary>Llama a la ruta y devuelve su error, o null si terminó con éxito.</summary>
    private static async Task<CaeManager.Domain.Common.Error?> LlamarAsync(
        string ruta, ManejadorFijo manejador, IOptions<AnthropicOptions>? opciones = null)
    {
        opciones ??= Opciones;
        var http = new HttpClient(manejador);

        switch (ruta)
        {
            case RutasAnthropic.Asistente:
                {
                    var r = await new AnthropicAsistenteIaService(http, opciones, NullLogger<AnthropicAsistenteIaService>.Instance)
                        .PreguntarAsync([new MensajeChatDto(RolMensajeChat.Usuario, "Pregunta")], CancellationToken.None);
                    return r.EsFallido ? r.Error : null;
                }
            case RutasAnthropic.RelevanciaCae:
                {
                    var r = await new AnthropicDeteccionRelevanciaCaeService(http, opciones, NullLogger<AnthropicDeteccionRelevanciaCaeService>.Instance)
                        .DetectarAsync([new(string.Empty, "Conversación de prueba")]);
                    return r.EsFallido ? r.Error : null;
                }
            case RutasAnthropic.VisitaCorreo:
                {
                    var r = await new AnthropicDeteccionVisitaCorreoService(http, opciones, NullLogger<AnthropicDeteccionVisitaCorreoService>.Instance)
                        .DetectarAsync("Correo de prueba", [], new DateOnly(2026, 10, 9));
                    return r.EsFallido ? r.Error : null;
                }
            case RutasAnthropic.GestionCorreo:
                {
                    var r = await new AnthropicDeteccionGestionCorreoService(http, opciones, NullLogger<AnthropicDeteccionGestionCorreoService>.Instance)
                        .DetectarAsync("Correo de prueba", [], []);
                    return r.EsFallido ? r.Error : null;
                }
            case RutasAnthropic.Trabajadores:
                {
                    var r = await new AnthropicExtraccionTrabajadoresIaService(http, opciones, NullLogger<AnthropicExtraccionTrabajadoresIaService>.Instance)
                        .ExtraerAsync([1, 2, 3]);
                    return r.EsFallido ? r.Error : null;
                }
            case RutasAnthropic.Ocr:
                {
                    var r = await new AnthropicDocumentAIProvider(http, opciones, NullLogger<AnthropicDocumentAIProvider>.Instance)
                        .ExtraerTextoAsync([1, 2, 3], "documento.pdf");
                    return r.EsFallido ? r.Error : null;
                }
            case RutasAnthropic.ExtraccionEstructurada:
                {
                    var r = await new AnthropicDocumentAIProvider(http, opciones, NullLogger<AnthropicDocumentAIProvider>.Instance)
                        .ExtraerEstructuradoAsync("Texto del documento", "Formación");
                    return r.EsFallido ? r.Error : null;
                }
            default:
                throw new ArgumentOutOfRangeException(nameof(ruta), ruta, "Ruta de extracción desconocida.");
        }
    }

    /// <summary>
    /// «esDocumentoCae» es nuevo en el contrato (DN-K): un booleano, o su texto, se lee; cualquier otra forma, o su
    /// ausencia, es null («no se sabe», nunca «no CAE») y no tumba el resto de la extracción.
    /// </summary>
    [Theory]
    [InlineData(""","esDocumentoCae":true""", true)]
    [InlineData(""","esDocumentoCae":false""", false)]
    [InlineData(""","esDocumentoCae":"true" """, true)]
    [InlineData(""","esDocumentoCae":"False" """, false)]
    [InlineData(""","esDocumentoCae":"sí" """, null)]
    [InlineData(""","esDocumentoCae":1""", null)]
    [InlineData(""","esDocumentoCae":null""", null)]
    [InlineData("", null)]
    public async Task La_indicacion_esDocumentoCae_se_lee_solo_si_es_un_booleano_claro(string fragmento, bool? esperado)
    {
        var json = """{"tipoDetectado":"Certificado","campos":{"cifEmpresa":"B12345674"},"confianzaGeneral":88""" + fragmento + "}";
        var manejador = new ManejadorFijo(Respuesta("end_turn", json));
        var proveedor = new AnthropicDocumentAIProvider(new HttpClient(manejador), Opciones, NullLogger<AnthropicDocumentAIProvider>.Instance);

        var resultado = await proveedor.ExtraerEstructuradoAsync("Texto", "Certificado");

        resultado.EsExitoso.Should().BeTrue();
        resultado.Valor.EsDocumentoCae.Should().Be(esperado);
        resultado.Valor.ConfianzaGeneral.Should().Be(88);
        resultado.Valor.Campos.Should().ContainKey("cifEmpresa");
    }

    /// <summary>
    /// El prompt pide texto en cada campo, pero el modelo puede devolver otra forma en uno solo (un RNT con varios
    /// trabajadores invita a una lista). Ese campo no tumba la extracción ni los demás: un booleano vale en los campos
    /// de sí o no, y cualquier otra forma se omite.
    /// </summary>
    [Theory]
    [InlineData("tieneFirma", "true", "true")]
    [InlineData("tieneFirma", "false", "false")]
    [InlineData("especificoPuestoTrabajo", "true", "true")]
    [InlineData("tieneFirma", "null", null)]
    public async Task Un_booleano_en_un_campo_de_si_o_no_se_lee_sin_tumbar_los_demas(string campo, string valorJson, string? esperado)
    {
        var json = "{\"tipoDetectado\":\"Certificado\",\"campos\":{\"cifEmpresa\":\"B12345674\",\"fechaEmision\":\"2026-01-15\",\"" + campo + "\":"
            + valorJson + "},\"confianzaGeneral\":88,\"esDocumentoCae\":true}";
        var manejador = new ManejadorFijo(Respuesta("end_turn", json));
        var proveedor = new AnthropicDocumentAIProvider(new HttpClient(manejador), Opciones, NullLogger<AnthropicDocumentAIProvider>.Instance);

        var resultado = await proveedor.ExtraerEstructuradoAsync("Texto", "Certificado");

        resultado.EsExitoso.Should().BeTrue();
        resultado.Valor.Campos.Should().Contain(campo, esperado);
        resultado.Valor.Campos.Should().Contain("cifEmpresa", "B12345674");
        resultado.Valor.Campos.Should().Contain("fechaEmision", "2026-01-15");
        resultado.Valor.TipoDetectado.Should().Be("Certificado");
        resultado.Valor.ConfianzaGeneral.Should().Be(88);
        resultado.Valor.EsDocumentoCae.Should().BeTrue();
    }

    [Theory]
    [InlineData("""["Ana Pérez","Luis Gómez"]""")]
    [InlineData("""{"nombre":"Ana Pérez","dni":"12345678Z"}""")]
    [InlineData("[]")]
    [InlineData("{}")]
    public async Task Un_campo_lista_u_objeto_se_omite_sin_tumbar_los_demas(string valorJson)
    {
        var json = "{\"tipoDetectado\":\"RNT\",\"campos\":{\"cifEmpresa\":\"B12345674\",\"nombreTrabajador\":"
            + valorJson + ",\"tieneFirma\":\"true\"},\"confianzaGeneral\":75}";
        var manejador = new ManejadorFijo(Respuesta("end_turn", json));
        var proveedor = new AnthropicDocumentAIProvider(new HttpClient(manejador), Opciones, NullLogger<AnthropicDocumentAIProvider>.Instance);

        var resultado = await proveedor.ExtraerEstructuradoAsync("Texto", "RNT");

        resultado.EsExitoso.Should().BeTrue();
        resultado.Valor.Campos.Should().NotContainKey("nombreTrabajador");
        resultado.Valor.Campos.Should().Contain("cifEmpresa", "B12345674");
        resultado.Valor.Campos.Should().Contain("tieneFirma", "true");
        resultado.Valor.TipoDetectado.Should().Be("RNT");
        resultado.Valor.ConfianzaGeneral.Should().Be(75);
    }

    [Theory]
    [InlineData("nombreTrabajador")]
    [InlineData("AnaPerez")]
    [InlineData("DNI12345678Z")]
    [InlineData("X1234567L")]
    [InlineData("Ana Pérez (DNI 12345678Z)")]
    [InlineData("campo\\n12345678Z")]
    public async Task Un_campo_omitido_no_deja_ni_su_clave_ni_su_contenido_en_el_registro(string claveJson)
    {
        var json = "{\"tipoDetectado\":\"RNT\",\"campos\":{\"" + claveJson
            + "\":[\"Luis Gómez\"],\"cifEmpresa\":\"B12345674\"},\"confianzaGeneral\":75}";
        var registro = new RegistroEnMemoria();

        var resultado = await ExtraerAsync(json, registro);

        resultado.EsExitoso.Should().BeTrue();
        resultado.Valor.Campos.Should().ContainSingle().Which.Key.Should().Be("cifEmpresa");
        registro.Mensajes.Should().ContainSingle(m => m.Contains("omite 1 campos"));
        registro.Mensajes.Should().NotContain(m => m.Contains("Luis Gómez") || m.Contains("nombreTrabajador")
            || m.Contains("Perez") || m.Contains("Pérez") || m.Contains("12345678Z") || m.Contains("X1234567L") || m.Contains('\n'));
    }

    [Theory]
    [InlineData("false", "true")]
    [InlineData("true", "false")]
    [InlineData("\"false\"", "\"true\"")]
    [InlineData("[]", "true")]
    public async Task Una_firma_repetida_con_valores_distintos_no_consta(string primero, string segundo)
    {
        var json = "{\"tipoDetectado\":\"Certificado\",\"campos\":{\"tieneFirma\":" + primero + ",\"tieneFirma\":" + segundo
            + ",\"cifEmpresa\":\"B12345674\"},\"confianzaGeneral\":95}";

        var resultado = await ExtraerAsync(json);

        resultado.EsExitoso.Should().BeTrue();
        resultado.Valor.Campos.Should().NotContainKey("tieneFirma");
        resultado.Valor.Campos.Should().Contain("cifEmpresa", "B12345674");
    }

    [Fact]
    public async Task Una_firma_contradictoria_con_otras_mayusculas_no_consta()
    {
        var resultado = await ExtraerAsync(
            """{"tipoDetectado":"Certificado","campos":{"TieneFirma":false,"tieneFirma":true,"cifEmpresa":"B12345674"},"confianzaGeneral":95}""");

        resultado.EsExitoso.Should().BeTrue();
        resultado.Valor.Campos.Should().ContainSingle().Which.Key.Should().Be("cifEmpresa");
    }

    [Theory]
    [InlineData("""{"tieneFirma":true,"tieneFirma":"true"}""")]
    [InlineData("""{"TieneFirma":true,"tieneFirma":true}""")]
    public async Task Un_campo_repetido_con_el_mismo_valor_se_conserva(string campos)
    {
        var resultado = await ExtraerAsync("{\"tipoDetectado\":\"Certificado\",\"campos\":" + campos + ",\"confianzaGeneral\":95}");

        resultado.EsExitoso.Should().BeTrue();
        resultado.Valor.Campos.Should().Contain("tieneFirma", "true");
    }

    [Theory]
    [InlineData("""{"tipoDetectado":"RNT","campos":null,"confianzaGeneral":75}""")]
    [InlineData("""{"tipoDetectado":"RNT","confianzaGeneral":75}""")]
    public async Task Sin_campos_la_extraccion_sigue_siendo_valida(string json)
    {
        var resultado = await ExtraerAsync(json);

        resultado.EsExitoso.Should().BeTrue();
        resultado.Valor.Campos.Should().BeEmpty();
    }

    [Theory]
    [InlineData("fechaEmision", "12.5")]
    [InlineData("fechaVencimiento", "12.5")]
    [InlineData("documentoIdentidadTrabajador", "12345678.9")]
    [InlineData("nombreTrabajador", "false")]
    [InlineData("nombreEmpresa", "true")]
    [InlineData("tieneFirma", "1")]
    public async Task Un_valor_que_no_es_texto_no_se_da_por_leido(string campo, string valorJson)
    {
        var resultado = await ExtraerAsync(
            "{\"tipoDetectado\":\"Certificado\",\"campos\":{\"" + campo + "\":" + valorJson + ",\"cifEmpresa\":\"B12345674\"},\"confianzaGeneral\":95}");

        resultado.EsExitoso.Should().BeTrue();
        resultado.Valor.Campos.Should().NotContainKey(campo);
        resultado.Valor.Campos.Should().Contain("cifEmpresa", "B12345674");
    }

    [Theory]
    [InlineData("""{"tipoDetectado":"RNT","campos":{"nombre":"\uD800"},"confianzaGeneral":75}""")]
    [InlineData("""{"tipoDetectado":"RNT","campos":{"\uD800":"x"},"confianzaGeneral":75}""")]
    [InlineData("""{"tipoDetectado":"RNT","campos":{},"esDocumentoCae":"\uD800","confianzaGeneral":75}""")]
    [InlineData("""{"tipoDetectado":"RNT","campos":["x"],"confianzaGeneral":75}""")]
    [InlineData("""{"tipoDetectado":"RNT","campos":"x","confianzaGeneral":75}""")]
    [InlineData("""{"tipoDetectado":"RNT","campos":{"tieneFirma":false},"campos":{"tieneFirma":true},"confianzaGeneral":75}""")]
    [InlineData("""{"tipoDetectado":"RNT","campos":{"tieneFirma":false},"CAMPOS":{"tieneFirma":true},"confianzaGeneral":75}""")]
    [InlineData("""{"tipoDetectado":"RNT","campos":{},"confianzaGeneral":5,"confianzaGeneral":95}""")]
    [InlineData("""{"tipoDetectado":"RNT","campos":{},"esDocumentoCae":false,"esDocumentoCae":true,"confianzaGeneral":75}""")]
    public async Task Unos_campos_ilegibles_dan_respuesta_invalida_y_no_una_excepcion(string json)
    {
        var resultado = await ExtraerAsync(json);

        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Codigo.Should().Be("DocumentAIProvider.RespuestaInvalida");
    }

    [Fact]
    public async Task Un_fallo_del_registro_al_avisar_no_se_confunde_con_una_respuesta_invalida()
    {
        var extraer = () => ExtraerAsync(
            """{"tipoDetectado":"RNT","campos":{"nombreTrabajador":["x"]},"confianzaGeneral":75}""", new RegistroQueFallaAlAvisar());

        await extraer.Should().ThrowAsync<InvalidOperationException>().WithMessage(RegistroQueFallaAlAvisar.Mensaje);
    }

    private sealed class RegistroQueFallaAlAvisar : ILogger<AnthropicDocumentAIProvider>
    {
        public const string Mensaje = "El registro no está disponible.";

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (formatter(state, exception).Contains("omite"))
                throw new InvalidOperationException(Mensaje);
        }
    }

    private static Task<Result<ExtraccionEstructuradaDto>> ExtraerAsync(string json, ILogger<AnthropicDocumentAIProvider>? registro = null) =>
        new AnthropicDocumentAIProvider(new HttpClient(new ManejadorFijo(Respuesta("end_turn", json))), Opciones,
            registro ?? NullLogger<AnthropicDocumentAIProvider>.Instance).ExtraerEstructuradoAsync("Texto", "RNT");

    private sealed class RegistroEnMemoria : ILogger<AnthropicDocumentAIProvider>
    {
        public List<string> Mensajes { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Mensajes.Add(formatter(state, exception) + (exception is null ? "" : " " + exception));
    }

    private static string Respuesta(string motivoParada, string texto) =>
        JsonSerializer.Serialize(new
        {
            content = new object[]
            {
                // Un bloque de razonamiento delante del texto, como responde la API con el razonamiento activo.
                new { type = "thinking", thinking = "" },
                new { type = "text", text = texto }
            },
            stop_reason = motivoParada,
            model = "modelo-de-la-respuesta",
            usage = new { input_tokens = 10, output_tokens = 5 }
        });

    private sealed class ManejadorFijo(string cuerpoRespuesta) : HttpMessageHandler
    {
        public string? CuerpoRecibido { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            CuerpoRecibido = await request.Content!.ReadAsStringAsync(cancellationToken);

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(cuerpoRespuesta, Encoding.UTF8, "application/json")
            };
        }
    }
}
