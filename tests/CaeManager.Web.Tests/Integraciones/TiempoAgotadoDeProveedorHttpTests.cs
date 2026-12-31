using System.Net;
using System.Net.Http.Headers;
using System.Text;
using CaeManager.Application.Comunicaciones;
using CaeManager.Application.DependencyInjection;
using CaeManager.Application.Integraciones;
using CaeManager.Domain.Common;
using CaeManager.Domain.Comunicaciones;
using CaeManager.Infrastructure.DependencyInjection;
using CaeManager.Infrastructure.Integraciones;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Http.Resilience;
using Xunit;

namespace CaeManager.Web.Tests.Integraciones;

/// <summary>
/// Un tiempo de espera agotado de Microsoft Graph o de Meta termina en un <see cref="Result"/> fallido y no en una
/// excepción; la cancelación pedida por quien llama se sigue propagando. Los clientes son los que registra
/// <c>AddInfrastructure</c>, con su resiliencia real: solo se sustituyen el manejador de red y las esperas.
/// </summary>
public class TiempoAgotadoDeProveedorHttpTests
{
    private const string Token = "token-de-prueba";
    private const string TiempoAgotado = "Integraciones.Microsoft365.TiempoAgotado";
    private const string ErrorEnvio = "Integraciones.Microsoft365.ErrorEnvio";
    private const string TiempoAgotadoWhatsApp = "Integraciones.WhatsApp.TiempoAgotado";

    /// <summary>
    /// Plazo por intento de las pruebas que lo dejan vencer. Puede ser corto sin volverse inestable: las respuestas que
    /// no se retienen se completan en el acto, y la resiliencia solo corta lo que sigue esperando.
    /// </summary>
    private static readonly TimeSpan PlazoCorto = TimeSpan.FromMilliseconds(200);

    private static readonly BuzonGraph Buzon = new("buzon@ejemplo.test", EsCompartido: false);

    /// <summary>Va por <c>/users/…</c>, que tiene su propio camino de envío en el cliente.</summary>
    private static readonly BuzonGraph BuzonCompartido = new("compartido@ejemplo.test", EsCompartido: true);

    /// <summary>Cada petición a un proveedor que puede quedarse sin respuesta.</summary>
    public enum Llamada
    {
        TokenDeAplicacion,
        CanjeDeTokens,
        Perfil,
        IdentidadDelBuzon,
        Respuesta,
        CrearRespuestaConMarca,
        EnvioDeRespuestaConMarca,
        BorradorNuevo,
        EnvioDeBorradorNuevo,
        Mensaje,
        Adjunto,
        Carpetas,
        CarpetasHijas,
        Mensajes,
        CrearSuscripcion,
        RenovarSuscripcion,
        EliminarSuscripcion,
        Recibidos,
        TextoWhatsApp,
        MetadatosDeMedia,
        BinarioDeMedia,
    }

    public static TheoryData<Llamada> Todas() => new(Enum.GetValues<Llamada>());

    /// <summary>La llamada que entrega el mensaje: cortada a medias no se sabe si salió.</summary>
    private static readonly Llamada[] Entregan =
        [Llamada.Respuesta, Llamada.EnvioDeRespuestaConMarca, Llamada.EnvioDeBorradorNuevo, Llamada.TextoWhatsApp];

    public static TheoryData<Llamada> LasQueEntregan() => new(Entregan);

    public static TheoryData<Llamada> LasQueNoEntregan() => new(Enum.GetValues<Llamada>().Except(Entregan));

    public static TheoryData<Llamada, bool> Rechazables()
    {
        var casos = new TheoryData<Llamada, bool>();
        foreach (var llamada in Enum.GetValues<Llamada>().Except([Llamada.CarpetasHijas]))
        {
            casos.Add(llamada, false);
            casos.Add(llamada, true);
        }

        return casos;
    }

    /// <summary>Con el estado basta: el cuerpo de una respuesta correcta no dice nada más.</summary>
    private static readonly Llamada[] SeDecidenPorElEstado =
        [Llamada.Respuesta, Llamada.EnvioDeRespuestaConMarca, Llamada.EnvioDeBorradorNuevo, Llamada.EliminarSuscripcion];

    /// <summary>Las que fallan si su cuerpo no llega. El texto de WhatsApp no está: aceptado, cuenta como enviado.</summary>
    public static TheoryData<Llamada, bool> NecesitanElCuerpo()
    {
        var casos = new TheoryData<Llamada, bool>();
        foreach (var llamada in Enum.GetValues<Llamada>().Except([.. SeDecidenPorElEstado, Llamada.TextoWhatsApp]))
            casos.Add(llamada, false);
        foreach (var llamada in new[] { Llamada.IdentidadDelBuzon, Llamada.BorradorNuevo, Llamada.Mensaje, Llamada.Adjunto })
            casos.Add(llamada, true);
        return casos;
    }

    /// <summary>El plazo que vence es el del intento, en la resiliencia: llega como <c>TimeoutRejectedException</c>.</summary>
    [Theory]
    [MemberData(nameof(Todas))]
    public async Task Sin_respuesta_a_tiempo_devuelve_un_fallo_controlado(Llamada llamada)
    {
        var red = new Red(async (peticion, cancelacion) =>
        {
            if (EsLaLlamada(llamada, peticion))
                await Task.Delay(Timeout.Infinite, cancelacion);
            return Correcta(peticion);
        });
        await using var servicios = Componer(red, timeoutPorIntento: PlazoCorto);

        var resultado = await LlamarAsync(servicios, llamada, CancellationToken.None);

        AfirmarTiempoAgotado(llamada, resultado);
        AfirmarQueElBorradorSeQueda(llamada, red);
    }

    /// <summary>El plazo que vence es el de <c>HttpClient</c>: llega como <c>TaskCanceledException</c>.</summary>
    [Theory]
    [MemberData(nameof(Todas))]
    public async Task El_plazo_de_HttpClient_devuelve_el_mismo_fallo(Llamada llamada)
    {
        var red = new Red((peticion, _) => EsLaLlamada(llamada, peticion)
            ? throw new TaskCanceledException()
            : Task.FromResult(Correcta(peticion)));
        await using var servicios = Componer(red);

        var resultado = await LlamarAsync(servicios, llamada, CancellationToken.None);

        AfirmarTiempoAgotado(llamada, resultado);
        AfirmarQueElBorradorSeQueda(llamada, red);
    }

    /// <summary>El correo pudo salir: borrar el borrador podría borrar el correo enviado.</summary>
    private static void AfirmarQueElBorradorSeQueda(Llamada llamada, Red red)
    {
        if (Entregan.Contains(llamada))
            red.Peticiones.Should().NotContain(p => p.Metodo == HttpMethod.Delete);
    }

    /// <summary>Cerrar la pantalla durante la entrega no la corta: el resultado se sabe y se puede registrar.</summary>
    [Theory]
    [MemberData(nameof(LasQueEntregan))]
    public async Task Cancelar_durante_la_entrega_no_la_corta(Llamada llamada)
    {
        using var quienLlama = new CancellationTokenSource();
        var red = new Red(async (peticion, cancelacion) =>
        {
            if (EsLaLlamada(llamada, peticion))
            {
                await quienLlama.CancelAsync();
                cancelacion.ThrowIfCancellationRequested();
            }

            return Correcta(peticion);
        });
        await using var servicios = Componer(red);

        var resultado = await LlamarAsync(servicios, llamada, quienLlama.Token);

        resultado.EsExitoso.Should().BeTrue();
        red.Peticiones.Count(p => EsLaLlamada(llamada, p)).Should().Be(1);
    }

    /// <summary>Al leer el rechazo tampoco: consta que no salió, y el borrador se borra.</summary>
    [Theory]
    [MemberData(nameof(LasQueEntregan))]
    public async Task Cancelar_durante_la_entrega_no_cambia_un_rechazo(Llamada llamada)
    {
        using var quienLlama = new CancellationTokenSource();
        var red = new Red(async (peticion, _) =>
        {
            if (!EsLaLlamada(llamada, peticion))
                return Correcta(peticion);

            await quienLlama.CancelAsync();
            return ConCuerpo(new StringContent("{}"), HttpStatusCode.Forbidden);
        });
        await using var servicios = Componer(red);

        var resultado = await LlamarAsync(servicios, llamada, quienLlama.Token);

        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Codigo.Should().EndWith(".ErrorEnvio");
        if (llamada is Llamada.EnvioDeRespuestaConMarca or Llamada.EnvioDeBorradorNuevo)
            red.Peticiones.Should().Contain((HttpMethod.Delete, "/v1.0/me/messages/borrador-1"), "Microsoft no lo envió");
    }

    [Theory]
    [InlineData(Llamada.Respuesta)]
    [InlineData(Llamada.TextoWhatsApp)]
    public async Task Cancelado_antes_de_la_entrega_no_sale_nada(Llamada llamada)
    {
        var red = new Red((peticion, _) => Task.FromResult(Correcta(peticion)));
        await using var servicios = Componer(red);

        var llamar = () => LlamarAsync(servicios, llamada, new CancellationToken(canceled: true));

        await llamar.Should().ThrowAsync<OperationCanceledException>();
        red.Peticiones.Should().BeEmpty();
    }

    /// <summary>La puerta es lo último antes de enviar: si se cancela al terminarla, el borrador no sale.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Cancelado_justo_antes_de_enviar_el_borrador_no_sale(bool conMarca)
    {
        using var quienLlama = new CancellationTokenSource();
        var red = new Red((peticion, _) => Task.FromResult(Correcta(peticion)));
        await using var servicios = Componer(red);
        var graph = servicios.GetRequiredService<Microsoft365GraphClient>();
        async Task<bool> PuertaQueCancela(CancellationToken _)
        {
            await quienLlama.CancelAsync();
            return true;
        }

        Func<Task> enviar = conMarca
            ? () => graph.EnviarRespuestaAsync(
                Token, Buzon, "origen", LecturaDelDestinoGraph.Destino, "cuerpo", null, quienLlama.Token, contenidoIaRevisada: true, PuertaQueCancela)
            : () => graph.EnviarNuevoMensajeAsync(
                Token, Buzon, ["destino@ejemplo.test"], "asunto", "cuerpo", null, PuertaQueCancela, quienLlama.Token);

        await enviar.Should().ThrowAsync<OperationCanceledException>();
        red.Peticiones.Should().NotContain(p => p.Ruta.EndsWith("/send", StringComparison.Ordinal));
        red.Peticiones.Should().Contain((HttpMethod.Delete, "/v1.0/me/messages/borrador-1"));
    }

    [Theory]
    [MemberData(nameof(LasQueNoEntregan))]
    public async Task La_cancelacion_pedida_por_quien_llama_se_propaga(Llamada llamada)
    {
        using var quienLlama = new CancellationTokenSource();
        var red = new Red(async (peticion, cancelacion) =>
        {
            if (EsLaLlamada(llamada, peticion))
            {
                await quienLlama.CancelAsync();
                await Task.Delay(Timeout.Infinite, cancelacion);
            }

            return Correcta(peticion);
        });
        await using var servicios = Componer(red);

        var llamar = () => LlamarAsync(servicios, llamada, quienLlama.Token);

        await llamar.Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task Si_no_da_tiempo_a_leer_la_marca_el_borrador_se_borra_y_no_se_envia()
    {
        var red = new Red(async (peticion, cancelacion) =>
        {
            if (EsLecturaDeLaMarca(peticion))
                await Task.Delay(Timeout.Infinite, cancelacion);
            return Correcta(peticion);
        });
        await using var servicios = Componer(red, timeoutPorIntento: PlazoCorto);

        var resultado = await LlamarAsync(servicios, Llamada.EnvioDeRespuestaConMarca, CancellationToken.None);

        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Codigo.Should().Be(ErrorEnvio);
        red.Peticiones.Should().Contain((HttpMethod.Delete, "/v1.0/me/messages/borrador-1"));
        red.Peticiones.Should().NotContain(p => p.Ruta.EndsWith("/send", StringComparison.Ordinal));
    }

    /// <summary>Lo que se concede a un cuerpo que no llega. Lo gobierna <see cref="RelojManual"/>, no el reloj real.</summary>
    private static readonly TimeSpan PlazoDelCuerpo = TimeSpan.FromSeconds(30);

    /// <summary>Todavía dentro del plazo: con uno recortado, la lectura ya se habría cortado.</summary>
    private static readonly TimeSpan CasiElPlazo = TimeSpan.FromSeconds(29);

    /// <summary>Solo corta una prueba colgada: con el plazo en su sitio no se llega a agotar.</summary>
    private static readonly TimeSpan GuardaDePrueba = TimeSpan.FromSeconds(10);

    [Theory]
    [InlineData(19, true)]
    [InlineData(21, false)]
    public async Task Las_continuaciones_con_cursores_distintos_comparten_un_minuto_y_al_vencer_se_espera_el_correo_entero(
        int segundosDeLaTercera, bool completo)
    {
        const string ruta = "https://graph.microsoft.com/v1.0/me/messages/mensaje-1/attachments?$skip=";
        var reloj = new RelojManual();
        var paginas = 0;
        var red = new Red((peticion, _) =>
        {
            if (EsLaLlamada(Llamada.Mensaje, peticion))
                return Task.FromResult(Respuesta($$$"""
                    {"from":{"emailAddress":{"address":"origen@ejemplo.test"}},"receivedDateTime":"2026-11-09T10:00:00Z",
                     "conversationId":"hilo","body":{"content":"Hola"},"hasAttachments":true,
                     "attachments":[{"id":"a"}],"attachments@odata.nextLink":"{{{ruta}}}1"}
                    """));

            paginas++;
            if (paginas == 4) return Task.FromResult(Respuesta("""{"value":[{"id":"fin"}]}"""));
            // Cada respuesta llega dentro de su plazo individual. Solo vence la suma de las esperas.
            reloj.Avanzar(TimeSpan.FromSeconds(paginas == 3 ? segundosDeLaTercera : 20));
            return Task.FromResult(Respuesta($$"""
                {"value":[{"id":"b{{paginas}}"}],"@odata.nextLink":"{{ruta}}{{paginas + 1}}"}
                """));
        });
        await using var servicios = Componer(red, reloj: reloj);

        var resultado = await LlamarAsync(servicios, Llamada.Mensaje, CancellationToken.None).WaitAsync(GuardaDePrueba);

        resultado.EsExitoso.Should().Be(completo);
        if (!completo) resultado.Error.Codigo.Should().Be(CodigosErrorMicrosoft365.MensajeIncompleto);
        paginas.Should().Be(completo ? 4 : 3);

        static HttpResponseMessage Respuesta(string cuerpo) => new(HttpStatusCode.OK)
        {
            Content = new StringContent(cuerpo, Encoding.UTF8, "application/json"),
        };
    }

    /// <summary>Llegan las cabeceras y el cuerpo deja de llegar: ni la resiliencia ni <c>HttpClient</c> cubren esa lectura.</summary>
    [Theory]
    [MemberData(nameof(NecesitanElCuerpo))]
    public async Task Cabeceras_sin_cuerpo_devuelven_un_fallo_controlado(Llamada llamada, bool compartido)
    {
        var reloj = new RelojManual();
        var parado = NuevaSenal();
        var red = new Red((peticion, _) => Task.FromResult(EsLaLlamada(llamada, peticion)
            ? ConCuerpo(new CuerpoParado(parado))
            : Correcta(peticion)));
        await using var servicios = Componer(red, reloj: reloj);

        var tarea = LlamarAsync(servicios, llamada, CancellationToken.None, compartido);
        await parado.Task.WaitAsync(GuardaDePrueba);
        reloj.Avanzar(PlazoDelCuerpo);
        var resultado = await tarea.WaitAsync(GuardaDePrueba);

        AfirmarTiempoAgotado(llamada, resultado);
    }

    /// <summary>Microsoft ya dijo que sí: un fallo invitaría a mandar el correo otra vez.</summary>
    [Theory]
    [InlineData(Llamada.Respuesta, false)]
    [InlineData(Llamada.Respuesta, true)]
    [InlineData(Llamada.EnvioDeRespuestaConMarca, false)]
    [InlineData(Llamada.EnvioDeRespuestaConMarca, true)]
    [InlineData(Llamada.EnvioDeBorradorNuevo, false)]
    [InlineData(Llamada.EnvioDeBorradorNuevo, true)]
    [InlineData(Llamada.EliminarSuscripcion, false)]
    public async Task Lo_que_Microsoft_acepta_no_espera_a_un_cuerpo_que_no_llega(Llamada llamada, bool compartido)
    {
        var red = new Red((peticion, _) => Task.FromResult(EsLaLlamada(llamada, peticion)
            ? ConCuerpo(new CuerpoParado(NuevaSenal()))
            : Correcta(peticion)));
        await using var servicios = Componer(red, reloj: new RelojManual());

        var resultado = await LlamarAsync(servicios, llamada, CancellationToken.None, compartido).WaitAsync(GuardaDePrueba);

        resultado.EsExitoso.Should().BeTrue();
        red.Peticiones.Count(p => EsLaLlamada(llamada, p)).Should().Be(1);
    }

    [Theory]
    [InlineData("parado")]
    [InlineData("cortado")]
    [InlineData("<html>")]
    [InlineData("[]")]
    [InlineData("""{"messages":[]}""")]
    [InlineData("""{"messages":[{"id":""}]}""")]
    [InlineData("""{"messages":[{"id":"\ud800"}]}""")]
    [InlineData("""{"messages":[{"id":"wamid-\u0000"}]}""")]
    [InlineData("largo")]
    [InlineData("enorme")]
    [InlineData("abandonado")]
    public async Task Un_WhatsApp_aceptado_sin_identificador_legible_cuenta_como_enviado(string cuerpo)
    {
        var reloj = new RelojManual();
        var parado = NuevaSenal();
        var red = new Red((_, _) => Task.FromResult(ConCuerpo(cuerpo switch
        {
            "parado" => new CuerpoParado(parado),
            "cortado" => new CuerpoCortado(),
            // No cabe en el Mensaje, que lo rechazaría con el envío ya hecho.
            "largo" => new StringContent($$"""{"messages":[{"id":"{{new string('a', Mensaje.LongitudMaximaMensajeExternoId + 1)}}"}]}"""),
            "enorme" => new StringContent("""{"messages":[{"id":"wamid-1"}]}""" + new string(' ', 64 * 1024)),
            // La lectura se cancela sola, sin que lo pida quien llama ni venza un plazo.
            "abandonado" => new CuerpoPorFragmentos(() => throw new OperationCanceledException(), "{"u8.ToArray()),
            _ => new StringContent(cuerpo),
        })));
        await using var servicios = Componer(red, reloj: reloj);

        var tarea = servicios.GetRequiredService<IWhatsAppCloudApiClient>()
            .EnviarTextoAsync(Token, "linea-1", "+34600000000", "texto", CancellationToken.None);
        if (cuerpo == "parado")
        {
            await parado.Task.WaitAsync(GuardaDePrueba);
            reloj.Avanzar(PlazoDelCuerpo);
        }

        var resultado = await tarea.WaitAsync(GuardaDePrueba);

        resultado.EsExitoso.Should().BeTrue();
        resultado.Valor.Should().BeNull();
        red.Peticiones.Should().ContainSingle();
    }

    [Fact]
    public async Task El_identificador_de_un_WhatsApp_con_preambulo_UTF8_se_lee()
    {
        var red = new Red((_, _) => Task.FromResult(ConCuerpo(new ByteArrayContent(
            [.. Encoding.UTF8.Preamble, .. """{"messages":[{"id":"wamid-1"}]}"""u8]))));
        await using var servicios = Componer(red);

        var resultado = await servicios.GetRequiredService<IWhatsAppCloudApiClient>()
            .EnviarTextoAsync(Token, "linea-1", "+34600000000", "texto", CancellationToken.None)
            .WaitAsync(GuardaDePrueba);

        resultado.EsExitoso.Should().BeTrue();
        resultado.Valor.Should().Be("wamid-1");
    }

    /// <summary>El estado ya dice qué pasó: que falte el detalle del error no lo convierte en un resultado incierto.</summary>
    [Theory]
    [MemberData(nameof(Rechazables))]
    public async Task Un_rechazo_sin_su_cuerpo_sigue_siendo_un_rechazo(Llamada llamada, bool cortado)
    {
        var reloj = new RelojManual();
        var parado = NuevaSenal();
        var red = new Red((peticion, _) => Task.FromResult(EsLaLlamada(llamada, peticion)
            ? ConCuerpo(cortado ? new CuerpoCortado() : new CuerpoParado(parado), HttpStatusCode.Forbidden)
            : Correcta(peticion)));
        await using var servicios = Componer(red, reloj: reloj);

        var tarea = LlamarAsync(servicios, llamada, CancellationToken.None);
        if (!cortado)
        {
            await parado.Task.WaitAsync(GuardaDePrueba);
            reloj.Avanzar(PlazoDelCuerpo);
        }

        var resultado = await tarea.WaitAsync(GuardaDePrueba);

        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Codigo.Should().NotEndWith(".TiempoAgotado").And.NotEndWith(".ErrorRed").And.NotBe(EnvioIncierto.Codigo);
        if (llamada is Llamada.EnvioDeRespuestaConMarca or Llamada.EnvioDeBorradorNuevo)
            red.Peticiones.Should().Contain((HttpMethod.Delete, "/v1.0/me/messages/borrador-1"), "Microsoft no lo envió");
    }

    [Theory]
    [InlineData(Llamada.CanjeDeTokens)]
    [InlineData(Llamada.EnvioDeBorradorNuevo)]
    [InlineData(Llamada.TextoWhatsApp)]
    public async Task Una_cancelacion_ajena_al_leer_un_rechazo_no_lo_cambia(Llamada llamada)
    {
        var red = new Red((peticion, _) => Task.FromResult(EsLaLlamada(llamada, peticion)
            ? ConCuerpo(new CuerpoPorFragmentos(() => throw new TaskCanceledException(), [1]), HttpStatusCode.Forbidden)
            : Correcta(peticion)));
        await using var servicios = Componer(red);

        var resultado = await LlamarAsync(servicios, llamada, CancellationToken.None).WaitAsync(GuardaDePrueba);

        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Codigo.Should().NotEndWith(".TiempoAgotado").And.NotEndWith(".ErrorRed").And.NotEndWith(".Transitorio").And.NotBe(EnvioIncierto.Codigo);
    }

    [Fact]
    public async Task La_cancelacion_de_quien_llama_al_leer_un_rechazo_se_propaga()
    {
        const Llamada llamada = Llamada.CanjeDeTokens;
        using var quienLlama = new CancellationTokenSource();
        var parado = NuevaSenal();
        var red = new Red((peticion, _) => Task.FromResult(EsLaLlamada(llamada, peticion)
            ? ConCuerpo(new CuerpoParado(parado), HttpStatusCode.Forbidden)
            : Correcta(peticion)));
        await using var servicios = Componer(red, reloj: new RelojManual());

        var tarea = LlamarAsync(servicios, llamada, quienLlama.Token);
        await parado.Task.WaitAsync(GuardaDePrueba);
        await quienLlama.CancelAsync();
        var llamar = () => tarea.WaitAsync(GuardaDePrueba);

        await llamar.Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task Un_rechazo_de_WhatsApp_con_un_texto_ilegible_sigue_siendo_un_rechazo()
    {
        var red = new Red((_, _) => Task.FromResult(ConCuerpo(
            new ByteArrayContent("""{"error":{"code":100,"type":"\ud800"}}"""u8.ToArray()), HttpStatusCode.BadRequest)));
        await using var servicios = Componer(red);

        var resultado = await LlamarAsync(servicios, Llamada.TextoWhatsApp, CancellationToken.None).WaitAsync(GuardaDePrueba);

        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Codigo.Should().NotEndWith(".TiempoAgotado").And.NotEndWith(".ErrorRed").And.NotBe(EnvioIncierto.Codigo);
    }

    /// <summary>Las carpetas hijas son un complemento: si Microsoft las niega, se listan las principales.</summary>
    [Fact]
    public async Task Un_rechazo_de_las_carpetas_hijas_sin_su_cuerpo_deja_las_principales()
    {
        var red = new Red((peticion, _) => Task.FromResult(EsLaLlamada(Llamada.CarpetasHijas, peticion)
            ? ConCuerpo(new CuerpoCortado(), HttpStatusCode.Forbidden)
            : Correcta(peticion)));
        await using var servicios = Componer(red);

        var resultado = await servicios.GetRequiredService<Microsoft365GraphClient>()
            .ListarCarpetasAsync(Token, Buzon, _ => Task.FromResult(true), CancellationToken.None)
            .WaitAsync(GuardaDePrueba);

        resultado.EsExitoso.Should().BeTrue();
        resultado.Valor.Should().ContainSingle().Which.CarpetaExternoId.Should().Be("carpeta-1");
        red.Peticiones.Should().Contain(p => EsLaLlamada(Llamada.CarpetasHijas, p));
    }

    [Fact]
    public async Task Un_429_con_el_cuerpo_parado_conserva_la_espera_que_pide_Microsoft()
    {
        var reloj = new RelojManual();
        var parado = NuevaSenal();
        var red = new Red((peticion, _) =>
        {
            var respuesta = ConCuerpo(new CuerpoParado(parado), HttpStatusCode.TooManyRequests);
            respuesta.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(120));
            return Task.FromResult(respuesta);
        });
        await using var servicios = Componer(red, reloj: reloj, reintentar: false);

        var tarea = LlamarAsync(servicios, Llamada.IdentidadDelBuzon, CancellationToken.None);
        await parado.Task.WaitAsync(GuardaDePrueba);
        reloj.Avanzar(PlazoDelCuerpo);
        var resultado = await tarea.WaitAsync(GuardaDePrueba);

        resultado.EsFallido.Should().BeTrue();
        resultado.Error.ReintentarTras.Should().Be(TimeSpan.FromSeconds(120));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Las_continuaciones_distintas_comparten_plazo_y_respetan_la_cancelacion_externa(bool cancelar)
    {
        const string ruta = "https://graph.microsoft.com/v1.0/me/messages/mensaje-1/attachments?$skiptoken=";
        var reloj = new RelojManual();
        using var parada = new CancellationTokenSource();
        var paginas = 0;
        var red = new Red((peticion, _) =>
        {
            if (EsLaLlamada(Llamada.Mensaje, peticion))
                return Task.FromResult(ConCuerpo(new StringContent($$$"""
                    {"from":{"emailAddress":{"address":"origen@ejemplo.test"}},"receivedDateTime":"2026-11-09T10:00:00Z",
                     "conversationId":"hilo","body":{"content":"Hola"},"attachments":[{"id":"a"}],
                     "attachments@odata.nextLink":"{{{ruta}}}0"}
                    """)));

            // Cada cuerpo tarda 14 s. La quinta página cruza el minuto y sin plazo se aceptaría la sexta.
            var pagina = ++paginas == 6
                ? """{"value":[{"id":"b"}]}"""
                : $$$"""{"value":[{"id":"a"}],"@odata.nextLink":"{{{ruta}}}{{{paginas}}}"}""";
            return Task.FromResult(ConCuerpo(new CuerpoPorFragmentos(() =>
            {
                if (cancelar)
                    parada.Cancel();
                reloj.Avanzar(TimeSpan.FromSeconds(14));
            }, Encoding.UTF8.GetBytes(pagina))));
        });
        await using var servicios = Componer(red, reloj: reloj);

        var lectura = LlamarAsync(servicios, Llamada.Mensaje, parada.Token).WaitAsync(GuardaDePrueba);
        if (cancelar)
        {
            Func<Task> esperar = () => lectura;
            await esperar.Should().ThrowAsync<OperationCanceledException>();
            paginas.Should().Be(1);
        }
        else
        {
            var resultado = await lectura;
            resultado.EsFallido.Should().BeTrue();
            resultado.Error.Codigo.Should().Be(CodigosErrorMicrosoft365.MensajeIncompleto);
            paginas.Should().Be(5);
        }
    }

    /// <summary>También en lo que no es un adjunto, el plazo es entre fragmentos.</summary>
    [Fact]
    public async Task Una_respuesta_que_avanza_despacio_se_lee_entera()
    {
        var reloj = new RelojManual();
        var red = new Red((peticion, _) => Task.FromResult(EsLaLlamada(Llamada.BorradorNuevo, peticion)
            ? ConCuerpo(new CuerpoPorFragmentos(() => reloj.Avanzar(CasiElPlazo),
                "{\"id\":\"borrador-1\","u8.ToArray(), "\"conversationId\":"u8.ToArray(), "\"hilo-1\"}"u8.ToArray()))
            : Correcta(peticion)));
        await using var servicios = Componer(red, reloj: reloj);

        var resultado = await LlamarAsync(servicios, Llamada.BorradorNuevo, CancellationToken.None).WaitAsync(GuardaDePrueba);

        resultado.EsExitoso.Should().BeTrue();
    }

    [Theory]
    [InlineData(Llamada.Mensaje, "Integraciones.Microsoft365.ErrorRed")]
    [InlineData(Llamada.Adjunto, "Integraciones.Microsoft365.ErrorRed")]
    [InlineData(Llamada.BinarioDeMedia, "Integraciones.WhatsApp.ErrorRed")]
    public async Task Una_conexion_cortada_a_medias_devuelve_un_fallo_de_red(Llamada llamada, string codigo)
    {
        var red = new Red((peticion, _) => Task.FromResult(EsLaLlamada(llamada, peticion)
            ? ConCuerpo(new CuerpoCortado())
            : Correcta(peticion)));
        await using var servicios = Componer(red);

        var resultado = await LlamarAsync(servicios, llamada, CancellationToken.None).WaitAsync(GuardaDePrueba);

        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Codigo.Should().Be(codigo);
    }

    [Theory]
    [MemberData(nameof(NecesitanElCuerpo))]
    public async Task La_cancelacion_con_el_cuerpo_parado_se_propaga(Llamada llamada, bool compartido)
    {
        using var quienLlama = new CancellationTokenSource();
        var parado = NuevaSenal();
        var red = new Red((peticion, _) => Task.FromResult(EsLaLlamada(llamada, peticion)
            ? ConCuerpo(new CuerpoParado(parado))
            : Correcta(peticion)));
        await using var servicios = Componer(red, reloj: new RelojManual());

        var tarea = LlamarAsync(servicios, llamada, quienLlama.Token, compartido);
        await parado.Task.WaitAsync(GuardaDePrueba);
        await quienLlama.CancelAsync();
        var llamar = () => tarea.WaitAsync(GuardaDePrueba);

        await llamar.Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task Si_el_cuerpo_de_la_marca_no_llega_el_borrador_se_borra_y_no_se_envia()
    {
        var reloj = new RelojManual();
        var parado = NuevaSenal();
        var red = new Red((peticion, _) => Task.FromResult(EsLecturaDeLaMarca(peticion)
            ? ConCuerpo(new CuerpoParado(parado))
            : Correcta(peticion)));
        await using var servicios = Componer(red, reloj: reloj);

        var tarea = LlamarAsync(servicios, Llamada.EnvioDeRespuestaConMarca, CancellationToken.None);
        await parado.Task.WaitAsync(GuardaDePrueba);
        reloj.Avanzar(PlazoDelCuerpo);
        var resultado = await tarea.WaitAsync(GuardaDePrueba);

        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Codigo.Should().Be(ErrorEnvio);
        red.Peticiones.Should().Contain((HttpMethod.Delete, "/v1.0/me/messages/borrador-1"));
        red.Peticiones.Should().NotContain(p => p.Ruta.EndsWith("/send", StringComparison.Ordinal));
    }

    /// <summary>El plazo del adjunto es entre fragmentos: una descarga lenta que avanza no se corta.</summary>
    [Theory]
    [InlineData(Llamada.Adjunto)]
    [InlineData(Llamada.BinarioDeMedia)]
    public async Task Un_adjunto_que_avanza_despacio_llega_entero(Llamada llamada)
    {
        var reloj = new RelojManual();
        // Tres fragmentos a veintinueve segundos cada uno: en total pasan del plazo, ninguno por separado.
        var resultado = await DescargarPorFragmentosAsync(llamada, reloj, CasiElPlazo);

        resultado.Should().Equal(1, 2, 3);
    }

    /// <summary>Con bytes ya recibidos, el corte tampoco devuelve un adjunto a medias.</summary>
    [Theory]
    [InlineData(Llamada.Adjunto)]
    [InlineData(Llamada.BinarioDeMedia)]
    public async Task Un_adjunto_que_se_para_a_medias_no_se_entrega(Llamada llamada)
    {
        var reloj = new RelojManual();
        var parado = NuevaSenal();
        var cuerpo = new CuerpoParado(parado, inicio: [1, 2, 3]);
        var red = new Red((peticion, _) => Task.FromResult(EsLaLlamada(llamada, peticion)
            ? ConCuerpo(cuerpo)
            : Correcta(peticion)));
        await using var servicios = Componer(red, reloj: reloj);

        var tarea = LlamarAsync(servicios, llamada, CancellationToken.None);
        await parado.Task.WaitAsync(GuardaDePrueba);
        reloj.Avanzar(CasiElPlazo);
        // El token de la lectura se cancela dentro de Avanzar; la tarea, en cambio, puede tardar en enterarse.
        cuerpo.Lectura.IsCancellationRequested.Should().BeFalse();
        tarea.IsCompleted.Should().BeFalse();
        reloj.Avanzar(PlazoDelCuerpo - CasiElPlazo);
        var resultado = await tarea.WaitAsync(GuardaDePrueba);

        AfirmarTiempoAgotado(llamada, resultado);
    }

    [Theory]
    [InlineData(Llamada.Adjunto, HttpStatusCode.PartialContent, false, false)]
    [InlineData(Llamada.BinarioDeMedia, HttpStatusCode.PartialContent, false, true)]
    [InlineData(Llamada.BinarioDeMedia, HttpStatusCode.OK, false, true)]
    [InlineData(Llamada.BinarioDeMedia, HttpStatusCode.PartialContent, false, false)]
    [InlineData(Llamada.Adjunto, HttpStatusCode.OK, true, false)]
    [InlineData(Llamada.BinarioDeMedia, HttpStatusCode.OK, true, false)]
    public async Task Un_archivo_parcial_se_reintenta_y_solo_se_entregan_los_bytes_completos(
        Llamada llamada, HttpStatusCode estado, bool conIntervalo, bool conTamanoDeclarado)
    {
        var descargas = 0;
        var red = new Red((peticion, _) =>
        {
            if (EsLaLlamada(Llamada.MetadatosDeMedia, peticion))
                return Task.FromResult(ConCuerpo(new StringContent(conTamanoDeclarado
                    ? """{"url":"https://lookaside.fbsbx.com/binario-1","file_size":4}"""
                    : """{"url":"https://lookaside.fbsbx.com/binario-1"}""")));
            if (!EsLaLlamada(llamada, peticion))
                return Task.FromResult(Correcta(peticion));
            if (++descargas > 1)
                return Task.FromResult(ConCuerpo(new ByteArrayContent([1, 2, 3, 4])));

            var fragmento = new ByteArrayContent([1, 2]);
            if (conIntervalo)
                fragmento.Headers.ContentRange = new ContentRangeHeaderValue(0, 1, 4);
            return Task.FromResult(ConCuerpo(fragmento, estado));
        });
        await using var servicios = Componer(red);

        var parcial = await LlamarAsync(servicios, llamada, CancellationToken.None);
        parcial.EsFallido.Should().BeTrue();
        parcial.Error.Codigo.Should().Be(llamada == Llamada.Adjunto
            ? CodigosErrorMicrosoft365.Transitorio : CodigosErrorWhatsApp.Transitorio);

        if (llamada == Llamada.Adjunto)
        {
            var completo = await servicios.GetRequiredService<Microsoft365GraphClient>()
                .ObtenerContenidoAdjuntoAsync(Token, Buzon, "mensaje-1", "adjunto-1", CancellationToken.None);
            completo.Valor.Should().Equal(1, 2, 3, 4);
        }
        else
        {
            var completo = await servicios.GetRequiredService<IWhatsAppCloudApiClient>()
                .DescargarMediaAsync(Token, "media-1", CancellationToken.None);
            completo.Valor.Contenido.Should().Equal(1, 2, 3, 4);
        }
        descargas.Should().Be(2);
    }

    private static async Task<byte[]> DescargarPorFragmentosAsync(Llamada llamada, RelojManual reloj, TimeSpan espera)
    {
        var red = new Red((peticion, _) => Task.FromResult(EsLaLlamada(llamada, peticion)
            ? ConCuerpo(new CuerpoPorFragmentos(() => reloj.Avanzar(espera), [1], [2], [3]))
            : Correcta(peticion)));
        await using var servicios = Componer(red, reloj: reloj);

        if (llamada == Llamada.Adjunto)
        {
            var adjunto = await servicios.GetRequiredService<Microsoft365GraphClient>()
                .ObtenerContenidoAdjuntoAsync(Token, Buzon, "mensaje-1", "adjunto-1", CancellationToken.None)
                .WaitAsync(GuardaDePrueba);
            adjunto.EsExitoso.Should().BeTrue();
            return adjunto.Valor;
        }

        var media = await servicios.GetRequiredService<IWhatsAppCloudApiClient>()
            .DescargarMediaAsync(Token, "media-1", CancellationToken.None)
            .WaitAsync(GuardaDePrueba);
        media.EsExitoso.Should().BeTrue();
        return media.Valor.Contenido;
    }

    private static TaskCompletionSource NuevaSenal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static HttpResponseMessage ConCuerpo(HttpContent cuerpo, HttpStatusCode estado = HttpStatusCode.OK) =>
        new(estado) { Content = cuerpo };

    /// <summary>En las que entregan un mensaje, un tiempo agotado no dice si salió.</summary>
    private static void AfirmarTiempoAgotado(Llamada llamada, Result resultado)
    {
        var (codigo, mensaje) = llamada switch
        {
            Llamada.TextoWhatsApp => (EnvioIncierto.Codigo, EnvioIncierto.WhatsApp.Mensaje),
            _ when Entregan.Contains(llamada) => (EnvioIncierto.Codigo, EnvioIncierto.Correo.Mensaje),
            Llamada.MetadatosDeMedia or Llamada.BinarioDeMedia => (TiempoAgotadoWhatsApp, "Meta no respondió a tiempo."),
            _ => (TiempoAgotado, "Microsoft no respondió a tiempo."),
        };

        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Codigo.Should().Be(codigo);
        resultado.Error.Mensaje.Should().Be(mensaje);
    }

    private static async Task<Result> LlamarAsync(
        IServiceProvider servicios, Llamada llamada, CancellationToken cancelacion, bool compartido = false)
    {
        var buzon = compartido ? BuzonCompartido : Buzon;
        var graph = servicios.GetRequiredService<Microsoft365GraphClient>();
        var whatsApp = servicios.GetRequiredService<IWhatsAppCloudApiClient>();
        return llamada switch
        {
            Llamada.TokenDeAplicacion => await graph.ObtenerTokenAplicacionAsync(Guid.NewGuid().ToString(), cancelacion),
            Llamada.CanjeDeTokens => await graph.RefrescarTokensAsync("refresco", cancelacion),
            Llamada.Perfil => await graph.ObtenerBuzonEmailAsync(Token, cancelacion),
            Llamada.IdentidadDelBuzon => await graph.ObtenerIdentidadBuzonAsync(Token, buzon, cancelacion),
            Llamada.Respuesta => await graph.EnviarRespuestaAsync(Token, buzon, "origen", LecturaDelDestinoGraph.Destino, "cuerpo", null, cancelacion),
            Llamada.CrearRespuestaConMarca or Llamada.EnvioDeRespuestaConMarca => await graph.EnviarRespuestaAsync(
                Token, buzon, "origen", LecturaDelDestinoGraph.Destino, "cuerpo", null, cancelacion, contenidoIaRevisada: true),
            Llamada.BorradorNuevo or Llamada.EnvioDeBorradorNuevo => await graph.EnviarNuevoMensajeAsync(
                Token, buzon, ["destino@ejemplo.test"], "asunto", "cuerpo", null, _ => Task.FromResult(true), cancelacion),
            Llamada.Mensaje => await graph.ObtenerMensajeAsync(Token, buzon, "mensaje-1", cancelacion),
            Llamada.Adjunto => await graph.ObtenerContenidoAdjuntoAsync(Token, buzon, "mensaje-1", "adjunto-1", cancelacion),
            Llamada.Carpetas or Llamada.CarpetasHijas => await graph.ListarCarpetasAsync(
                Token, Buzon, _ => Task.FromResult(true), cancelacion),
            Llamada.Mensajes => await graph.ListarMensajesAsync(Token, Buzon, "carpeta-1", 10, 0, cancelacion),
            Llamada.CrearSuscripcion => await graph.CrearSuscripcionAsync(
                Token, Buzon, "https://ejemplo.test/aviso", "estado", cancelacion),
            Llamada.RenovarSuscripcion => await graph.RenovarSuscripcionAsync(Token, "suscripcion-1", cancelacion),
            Llamada.EliminarSuscripcion => await graph.EliminarSuscripcionAsync(Token, "suscripcion-1", cancelacion),
            Llamada.Recibidos => await graph.ListarRecibidosDesdeAsync(Token, Buzon, DateTime.UtcNow.AddHours(-1), cancelacion),
            Llamada.TextoWhatsApp => await whatsApp.EnviarTextoAsync(Token, "linea-1", "+34600000000", "texto", cancelacion),
            _ => await whatsApp.DescargarMediaAsync(Token, "media-1", cancelacion),
        };
    }

    private static bool EsLecturaDeLaMarca((HttpMethod Metodo, string Ruta) peticion) =>
        peticion.Metodo == HttpMethod.Get && peticion.Ruta.EndsWith("/messages/borrador-1", StringComparison.Ordinal);

    private static bool EsLaLlamada(Llamada llamada, (HttpMethod Metodo, string Ruta) peticion)
    {
        var (metodo, ruta) = peticion;
        bool Es(HttpMethod esperado, string final) => metodo == esperado && ruta.EndsWith(final, StringComparison.Ordinal);

        return llamada switch
        {
            Llamada.TokenDeAplicacion or Llamada.CanjeDeTokens => Es(HttpMethod.Post, "/oauth2/v2.0/token"),
            Llamada.Perfil => Es(HttpMethod.Get, "/v1.0/me"),
            Llamada.IdentidadDelBuzon => Es(HttpMethod.Get, "/mailFolders('Inbox')"),
            Llamada.Respuesta => Es(HttpMethod.Post, "/reply"),
            Llamada.CrearRespuestaConMarca => Es(HttpMethod.Post, "/createReply"),
            Llamada.EnvioDeRespuestaConMarca or Llamada.EnvioDeBorradorNuevo => Es(HttpMethod.Post, "/send"),
            Llamada.BorradorNuevo => Es(HttpMethod.Post, "/messages"),
            Llamada.Mensaje => Es(HttpMethod.Get, "/messages/mensaje-1"),
            Llamada.Adjunto => Es(HttpMethod.Get, "/$value"),
            Llamada.Carpetas => Es(HttpMethod.Get, "/me/mailFolders"),
            Llamada.CarpetasHijas => Es(HttpMethod.Get, "/childFolders"),
            Llamada.Mensajes => Es(HttpMethod.Get, "/mailFolders/carpeta-1/messages"),
            Llamada.CrearSuscripcion => Es(HttpMethod.Post, "/subscriptions"),
            Llamada.RenovarSuscripcion => Es(HttpMethod.Patch, "/subscriptions/suscripcion-1"),
            Llamada.EliminarSuscripcion => Es(HttpMethod.Delete, "/subscriptions/suscripcion-1"),
            Llamada.Recibidos => Es(HttpMethod.Get, "/mailFolders('Inbox')/messages"),
            Llamada.TextoWhatsApp => Es(HttpMethod.Post, "/linea-1/messages"),
            Llamada.MetadatosDeMedia => Es(HttpMethod.Get, "/media-1"),
            _ => Es(HttpMethod.Get, "/binario-1"),
        };
    }

    private static HttpResponseMessage Correcta((HttpMethod Metodo, string Ruta) peticion)
    {
        var ruta = peticion.Ruta;
        var cuerpo =
            EsLecturaDeLaMarca(peticion)
                ? $$"""{"{{LecturaDelDestinoGraph.Destinatarios}},"internetMessageHeaders":[{"name":"{{OrigenContenidoEnvio.NombreCabecera}}","value":"{{OrigenContenidoEnvio.ValorCabeceraIaRevisada}}"}]}"""
            : ruta.EndsWith("/messages/origen", StringComparison.Ordinal)
                ? LecturaDelDestinoGraph.Json()
            : ruta.EndsWith("/mailFolders", StringComparison.Ordinal)
                ? """{"value":[{"id":"carpeta-1","displayName":"Entrada"}]}"""
            : ruta.EndsWith("/media-1", StringComparison.Ordinal)
                ? """{"url":"https://lookaside.fbsbx.com/binario-1","mime_type":"application/pdf"}"""
            : """{"id":"borrador-1","conversationId":"hilo-1"}""";

        return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(cuerpo, Encoding.UTF8, "application/json") };
    }

    private static ServiceProvider Componer(
        Red red, TimeSpan? timeoutPorIntento = null, TimeProvider? reloj = null, bool reintentar = true)
    {
        var configuracion = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:CaeManagerDb"] = "Host=localhost;Database=no_se_conecta;Username=x;Password=x",
            ["ConnectionStrings:CaeManagerDbRuntime"] = "Host=localhost;Database=no_se_conecta;Username=x;Password=x",
            ["DataProtection:PermitirClavesSinCifrar"] = "true",
            ["Integraciones:Microsoft365:ClientId"] = "cliente-de-prueba",
            ["Integraciones:Microsoft365:ClientSecret"] = "secreto-de-prueba",
        }).Build();

        var servicios = new ServiceCollection();
        servicios.AddSingleton<IConfiguration>(configuracion);
        // Antes que AddApplication, que solo registra el reloj del sistema si no hay ninguno.
        if (reloj is not null)
            servicios.AddSingleton(reloj);
        servicios.AddApplication();
        servicios.AddInfrastructure(configuracion, new EntornoDeProduccion());

        // Los nombres son los que AddHttpClient<T> da a cada cliente tipado.
        foreach (var nombre in new[] { nameof(Microsoft365GraphClient), nameof(IWhatsAppCloudApiClient) })
            servicios.AddHttpClient(nombre).ConfigurePrimaryHttpMessageHandler(() => red);

        servicios.ConfigureAll<HttpStandardResilienceOptions>(opciones =>
        {
            opciones.Retry.Delay = TimeSpan.Zero;
            if (!reintentar)
                opciones.Retry.ShouldHandle = _ => ValueTask.FromResult(false);
            if (timeoutPorIntento is { } limite)
                opciones.AttemptTimeout.Timeout = limite;
        });

        return servicios.BuildServiceProvider();
    }

    private sealed class Red(
        Func<(HttpMethod Metodo, string Ruta), CancellationToken, Task<HttpResponseMessage>> responder) : HttpMessageHandler
    {
        public List<(HttpMethod Metodo, string Ruta)> Peticiones { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var peticion = (request.Method, request.RequestUri!.AbsolutePath);
            Peticiones.Add(peticion);
            return responder(peticion, cancellationToken);
        }

        // La factoría libera su manejador primario; este es de la prueba y no tiene nada que liberar.
        protected override void Dispose(bool disposing) { }
    }

    /// <summary>Cuerpo que entrega <c>inicio</c> y deja de llegar; solo termina si se cancela la lectura.</summary>
    private sealed class CuerpoParado(TaskCompletionSource parado, byte[]? inicio = null) : HttpContent
    {
        /// <summary>El token con el que se está leyendo el flujo parado.</summary>
        public CancellationToken Lectura { get; private set; }

        protected override Task<Stream> CreateContentReadStreamAsync() =>
            Task.FromResult<Stream>(new Flujo(async (destino, cancelacion) =>
            {
                if (inicio is { } primeros)
                {
                    inicio = null;
                    primeros.CopyTo(destino);
                    return primeros.Length;
                }

                Lectura = cancelacion;
                parado.TrySetResult();
                await Task.Delay(Timeout.Infinite, cancelacion);
                return 0;
            }));

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
            SerializeToStreamAsync(stream, context, CancellationToken.None);

        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken cancellationToken)
        {
            parado.TrySetResult();
            await Task.Delay(Timeout.Infinite, cancellationToken);
        }

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }
    }

    /// <summary>Cuerpo que entrega unos bytes y pierde la conexión.</summary>
    private sealed class CuerpoCortado : HttpContent
    {
        protected override Task<Stream> CreateContentReadStreamAsync()
        {
            var entregado = false;
            return Task.FromResult<Stream>(new Flujo((destino, _) =>
            {
                if (entregado)
                    throw new HttpIOException(HttpRequestError.ResponseEnded);

                entregado = true;
                destino.Span[0] = (byte)'{';
                return ValueTask.FromResult(1);
            }));
        }

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
            throw new HttpIOException(HttpRequestError.ResponseEnded);

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }
    }

    /// <summary>Cuerpo que llega a trozos; antes de cada uno pasa el tiempo que la prueba diga.</summary>
    private sealed class CuerpoPorFragmentos(Action esperar, params byte[][] fragmentos) : HttpContent
    {
        protected override Task<Stream> CreateContentReadStreamAsync()
        {
            var pendientes = new Queue<byte[]>(fragmentos);
            return Task.FromResult<Stream>(new Flujo((destino, cancelacion) =>
            {
                if (!pendientes.TryDequeue(out var fragmento))
                    return ValueTask.FromResult(0);

                esperar();
                cancelacion.ThrowIfCancellationRequested();
                fragmento.CopyTo(destino);
                return ValueTask.FromResult(fragmento.Length);
            }));
        }

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
            throw new NotSupportedException("El cuerpo se lee como flujo, no se vuelca entero.");

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }
    }

    private sealed class Flujo(Func<Memory<byte>, CancellationToken, ValueTask<int>> leer) : Stream
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            leer(buffer, cancellationToken);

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
