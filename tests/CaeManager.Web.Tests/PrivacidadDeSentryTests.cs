using System.Collections.Concurrent;
using System.Net;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using CaeManager.Application.Integraciones.ConectoresPlataformaCae;
using CaeManager.Domain.Integraciones;
using CaeManager.Infrastructure.AlertasOperativas;
using CaeManager.Infrastructure.Integraciones.ConectoresPlataformaCae.Dokify;
using CaeManager.Web.Services;
using FluentAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;
using Sentry;
using Sentry.AspNetCore;
using Sentry.Extensibility;
using Xunit;

namespace CaeManager.Web.Tests;

/// <summary>
/// <see cref="PrivacidadDeSentry.Configurar"/>, el mismo método que aplica <c>UseSentry</c> en Program.cs: sin
/// <c>sentry-trace</c> ni <c>baggage</c> hacia ningún host, con el <see cref="SentryHttpMessageHandler"/> real y el SDK
/// iniciado (control: sin la configuración, el SDK sí las manda), y migas de pan sin URLs, consultas ni correos en su
/// mensaje.
/// </summary>
[Collection(ColeccionInstrumentacionGlobal.Nombre)]
public class PrivacidadDeSentryTests
{
    [Fact]
    public async Task La_captura_operativa_envia_tipos_pilas_y_estado_sql_y_sanea_solo_su_evento()
    {
        const string codigo = "DocumentosIa.AnalisisFallido";
        const string codigoAgregado = "Prueba.FalloAgregado";
        const string mensajePrivado = "Documento de Persona Sintética persona@example.test";
        const string causaPrivada = "Teléfono +34900000001";
        const string rutaPrivada = "/archivos/nomina-persona.pdf";
        const string claveContextoDeCausa = "datos-del-documento-en-la-causa";
        const string datoDeSegundaCausa = "<dato>";
        const string mensajeControl = "Mensaje de una captura ordinaria";
        const string contextoControl = "Contexto de una captura ordinaria";
        var transporte = new TransporteQueAnota();
        var registroSdk = new DiagnosticoSdkQueAnota();
        using (IniciarSdk(opciones =>
               {
                   opciones.Debug = true;
                   opciones.DiagnosticLogger = registroSdk;
                   PrivacidadDeSentry.Configurar(opciones);
               }, transporte))
        {
            try
            {
                LanzarFalloDeArchivo(mensajePrivado, causaPrivada, rutaPrivada);
            }
            catch (FileNotFoundException excepcion)
            {
                excepcion.Data["sentry:tag:dato-privado"] = causaPrivada;
                excepcion.Data["sentry:context:" + rutaPrivada] = mensajePrivado;
                excepcion.InnerException!.Data["SENTRY:CONTEXT:" + claveContextoDeCausa] = causaPrivada;
                new SentryAlertaOperativa().CapturarExcepcionSinMensaje(excepcion, codigo);
            }

            new SentryAlertaOperativa().CapturarExcepcionSinMensaje(CrearFalloAgregado("Fallo operativo agrupado"), codigoAgregado);

            var excepcionOrdinaria = CrearFalloAgregado(mensajeControl);
            excepcionOrdinaria.Data["sentry:context:" + rutaPrivada] = contextoControl;
            SentrySdk.CaptureException(excepcionOrdinaria);
            PublicarFalloNoObservadoAjeno();
            await SentrySdk.FlushAsync(TimeSpan.FromSeconds(10));
        }

        registroSdk.Mensajes.Should().Contain(m => m.Contains(mensajeControl));
        registroSdk.Mensajes.Should().NotContain(m =>
            m.Contains(mensajePrivado) || m.Contains(causaPrivada) || m.Contains(rutaPrivada));
        transporte.Sobres.Should().HaveCount(3);
        var eventos = new List<string>();
        foreach (var sobre in transporte.Sobres)
        {
            using var flujo = new MemoryStream();
            await sobre.SerializeAsync(flujo, null);
            eventos.Add(Encoding.UTF8.GetString(flujo.ToArray()));
        }

        var ordinario = eventos.Should().ContainSingle(e => e.Contains(mensajeControl)).Which;
        ordinario.Should().NotContainAny(codigo, codigoAgregado);
        using var documentoOrdinario = JsonDocument.Parse(ordinario.Split('\n').Single(l => l.Contains("\"exception\":")));
        var eventoOrdinario = documentoOrdinario.RootElement;
        eventoOrdinario.GetProperty("contexts").GetProperty(rutaPrivada).GetString().Should().Be(contextoControl);
        eventoOrdinario.GetProperty("contexts").GetProperty("x").GetString().Should().Be(datoDeSegundaCausa);
        eventoOrdinario.GetProperty("tags").GetProperty("y").GetString().Should().Be(datoDeSegundaCausa);

        var agregado = eventos.Should().ContainSingle(e => e.Contains(codigoAgregado)).Which;
        using var documentoAgregado = JsonDocument.Parse(agregado.Split('\n').Single(l => l.Contains("\"exception\":")));
        var eventoAgregado = documentoAgregado.RootElement;
        eventoAgregado.GetProperty("contexts").TryGetProperty("x", out _).Should().BeFalse();
        (eventoAgregado.TryGetProperty("tags", out var etiquetas) && etiquetas.TryGetProperty("y", out _)).Should().BeFalse();
        agregado.Should().NotContain(datoDeSegundaCausa).And.NotContain(JsonEncodedText.Encode(datoDeSegundaCausa).ToString());

        var operativo = eventos.Should().ContainSingle(e => e.Contains(codigo)).Which;
        operativo.Should().NotContainAny("persona@example.test", "+34900000001", rutaPrivada, claveContextoDeCausa, "dato-privado");
        using var documento = JsonDocument.Parse(operativo.Split('\n').Single(l => l.Contains("\"exception\":")));
        var evento = documento.RootElement;
        evento.GetProperty("contexts").EnumerateObject().Select(p => p.Name).Should()
            .Contain(["app", "device", "os", "runtime", "trace", "Current Culture", "Memory Info", "ThreadPool Info", "Dynamic Code"]);
        evento.GetProperty("tags").GetProperty("sql_state").GetString().Should().Be("23505");
        var excepciones = evento.GetProperty("exception").GetProperty("values").EnumerateArray().ToArray();
        excepciones.Select(e => e.GetProperty("type").GetString())
            .Should().Equal(typeof(PostgresException).FullName, typeof(FileNotFoundException).FullName);
        foreach (var excepcion in excepciones)
        {
            if (excepcion.TryGetProperty("value", out var valor))
                (valor.ValueKind == JsonValueKind.Null || valor.GetString() == string.Empty).Should().BeTrue();
            var marcos = excepcion.GetProperty("stacktrace").GetProperty("frames").EnumerateArray().ToArray();
            marcos.Should().NotBeEmpty();
            marcos.SelectMany(m => m.EnumerateObject()).Select(p => p.Name).Should().NotContain("filename").And.NotContain("abs_path");
        }
        operativo.Should().Contain(nameof(LanzarFalloDeArchivo)).And.Contain(nameof(LanzarFalloPostgres));

        AggregateException CrearFalloAgregado(string mensaje)
        {
            var segundaCausa = new InvalidOperationException();
            segundaCausa.Data["sentry:context:x"] = datoDeSegundaCausa;
            segundaCausa.Data["sentry:tag:y"] = datoDeSegundaCausa;
            return new AggregateException(mensaje, new ArgumentException(), segundaCausa);
        }
    }

    private static void PublicarFalloNoObservadoAjeno()
    {
        var fallo = new InvalidOperationException("Fallo ajeno a las tres capturas");
        var publicado = false;
        void AlPublicarse(object? origen, UnobservedTaskExceptionEventArgs evento)
        {
            if (ReferenceEquals(evento.Exception.InnerException, fallo))
                publicado = true;
        }

        TaskScheduler.UnobservedTaskException += AlPublicarse;
        try
        {
            AbandonarTarea(fallo);
            GC.Collect();
            GC.WaitForPendingFinalizers();
            publicado.Should().BeTrue("el fallo ajeno debe publicarse con el SDK activo");
        }
        finally
        {
            TaskScheduler.UnobservedTaskException -= AlPublicarse;
        }

        // Al volver ya no queda ninguna referencia a la tarea, incluso en Debug.
        [MethodImpl(MethodImplOptions.NoInlining)]
        static void AbandonarTarea(Exception excepcion) => _ = Task.FromException(excepcion);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void LanzarFalloDeArchivo(string mensaje, string causa, string ruta)
    {
        try
        {
            LanzarFalloPostgres(causa);
        }
        catch (PostgresException excepcion)
        {
            throw new FileNotFoundException(mensaje, ruta, excepcion);
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void LanzarFalloPostgres(string causa) => throw new PostgresException(causa, "ERROR", "ERROR", "23505");

    private const string Guid = "0f8fad5b-d9cb-469f-a165-70867728950e";
    private const string Correo = "ana.prueba@ejemplo.test";

    private static readonly string[] Destinos =
    [
        "https://api.dokify.net/v1/employee/TEST0002B/docs",
        "https://cliente.ctaima.com/api/v2/workers",
        "https://host-arbitrario.invalid/ruta",
    ];

    [Fact]
    public void Tras_la_configuracion_la_lista_de_propagacion_queda_vacia_y_por_defecto_no_lo_esta()
    {
        new SentryOptions().TracePropagationTargets.Should().NotBeEmpty("control: el valor por defecto propaga a todo host");

        var opciones = new SentryOptions();
        PrivacidadDeSentry.Configurar(opciones);

        opciones.TracePropagationTargets.Should().BeEmpty();
    }

    [Fact]
    public async Task Tras_la_configuracion_ninguna_peticion_saliente_lleva_sentry_trace_ni_baggage_y_sin_ella_si()
    {
        var sinConfigurar = await CabecerasEnviadasAsync(_ => { });
        var configurado = await CabecerasEnviadasAsync(PrivacidadDeSentry.Configurar);

        foreach (var destino in Destinos)
        {
            sinConfigurar[destino].Should().Contain("sentry-trace", $"control: el SDK por defecto propaga a {destino}");
            configurado[destino].Should().NotContain("sentry-trace", destino).And.NotContain("baggage", destino);
        }
    }

    [Fact]
    public async Task Con_un_host_real_el_enlace_de_configuracion_no_vuelve_a_llenar_la_lista_de_propagacion()
    {
        // La configuración trae Sentry:TracePropagationTargets:0 = "control.invalid" (como la traería una variable de entorno
        // o un appsettings), un valor distinto del por defecto del SDK (".*"): el enlace de la sección "Sentry" corre sobre
        // SentryAspNetCoreOptions y no debe pisar a Configurar.
        var enlazada = await ListaDePropagacionDelHostAsync(PrivacidadDeSentry.Configurar);
        var control = await ListaDePropagacionDelHostAsync(_ => { });

        control.Should().Equal(["control.invalid"], "control: sin Configurar, el enlace sustituye el valor por defecto; si no corriera, la lista sería la de por defecto");
        enlazada.Should().BeEmpty();
        // Que el SDK global quede cerrado para el resto de la colección lo garantiza el finally de ListaDePropagacionDelHostAsync.
    }

    // El tiempo agotado se provoca lanzando la excepción y no con una entrada enorme: el generador de expresiones busca
    // el «@» o el «://» con IndexOf antes de recorrer el bucle, así que el coste es lineal y no hay entrada que agote
    // los 100 ms sin depender de la máquina. Que MensajeSinDatos pase por este método lo fija el test de Architecture.
    [Fact]
    public void Si_la_redaccion_agota_su_tiempo_el_mensaje_sale_vacio()
    {
        var resultado = PrivacidadDeSentry.RedactarConFalloCerrado(
            "Buzón " + Correo, _ => throw new System.Text.RegularExpressions.RegexMatchTimeoutException());

        resultado.Should().BeEmpty("fallo cerrado: un mensaje que no se pudo revisar a tiempo no sale");
    }

    [Fact]
    public void Si_la_redaccion_termina_el_mensaje_sale_redactado()
    {
        PrivacidadDeSentry.RedactarConFalloCerrado("Buzón " + Correo, m => m.Replace(Correo, "[correo]"))
            .Should().Be("Buzón [correo]", "control: sin tiempo agotado sale lo que devuelve la redacción");
    }

    [Fact]
    public void Un_mensaje_largo_sin_urls_ni_correos_sale_intacto_por_el_filtro_real()
    {
        // Control: el filtro real con sus dos expresiones no recorta un mensaje sin URL ni correo.
        var corto = new string('a', 1_000);
        var original = new Breadcrumb(corto, "default", null, "CaeManager.Infrastructure", BreadcrumbLevel.Info);

        var filtrada = PrivacidadDeSentry.FiltrarMigaDePan(original, new SentryHint());

        filtrada.Should().NotBeNull();
        filtrada!.Message.Should().Be(corto, "control: un mensaje sin URL ni correo no se recorta");
        filtrada.Category.Should().Be(original.Category);
        filtrada.Level.Should().Be(original.Level);
    }

    [Theory]
    // Miga HTTP con una ruta relativa: no es una URL, pero lleva el GUID; se queda con el método y el origen.
    [InlineData("http", "GET /v1/employee/" + Guid + "?correo=" + Correo, "GET https://api.dokify.net/")]
    [InlineData("http", "", "GET https://api.dokify.net/")]
    // Miga de log de HttpClient o de ASP.NET Core: la URL se queda con el esquema y el host, sin credenciales.
    [InlineData("System.Net.Http.HttpClient.Graph.LogicalHandler",
        "Sending HTTP request GET https://usuario:clave@graph.microsoft.com/v1.0/users/" + Correo + "/messages?$filter=id%20eq%20'" + Guid + "'",
        "Sending HTTP request GET https://graph.microsoft.com/")]
    [InlineData("Microsoft.AspNetCore.Hosting.Diagnostics",
        "Request starting HTTP/1.1 GET https://app.talveg.test:8443/empresas/" + Guid + "?q=" + Correo + " - - -",
        "Request starting HTTP/1.1 GET https://app.talveg.test:8443/ - - -")]
    // Un correo fuera de una URL se tacha; un GUID suelto se conserva (el Id del documento de un reintento de IA).
    [InlineData("CaeManager.Infrastructure", "Buzón " + Correo + " sincronizado", "Buzón [correo] sincronizado")]
    [InlineData(null, "Intento 2/3 falló para el documento " + Guid, "Intento 2/3 falló para el documento " + Guid)]
    public void La_miga_de_pan_sale_sin_urls_consultas_ni_correos_en_su_mensaje(string? categoria, string mensaje, string esperado)
    {
        var datos = categoria == "http"
            ? new Dictionary<string, string>
            {
                ["url"] = "https://api.dokify.net/v1/employee/" + Guid + "?correo=" + Correo,
                ["method"] = "GET",
                ["status_code"] = "200",
            }
            : new Dictionary<string, string> { ["dato"] = Correo };
        var original = new Breadcrumb(mensaje, categoria ?? "default", datos, categoria, BreadcrumbLevel.Info);

        var filtrada = PrivacidadDeSentry.FiltrarMigaDePan(original, new SentryHint());

        filtrada.Should().NotBeNull();
        filtrada!.Message.Should().Be(esperado);
        filtrada.Timestamp.Should().BeCloseTo(original.Timestamp, TimeSpan.FromSeconds(5));
        filtrada.Category.Should().Be(original.Category);
        filtrada.Level.Should().Be(original.Level);
        if (categoria == "http")
            filtrada.Data.Should().Equal(new Dictionary<string, string>
            {
                ["url"] = "https://api.dokify.net/",
                ["method"] = "GET",
                ["status_code"] = "200",
            }, "la miga HTTP sin marcar se queda con el origen, el método y el código");
        else
            filtrada.Data.Should().BeNullOrEmpty("fuera de una miga HTTP, los datos no salen: nadie ha revisado qué llevan");
    }

    [Fact]
    public void La_miga_de_navegacion_sale_sin_datos_y_con_el_mensaje_saneado()
    {
        var original = new Breadcrumb("Navegación a /buzones/" + Correo, "navigation", new Dictionary<string, string>
        {
            ["from"] = "/empresas/" + Guid,
            ["to"] = "/buzones/" + Correo + "/mensajes",
        }, "navigation", BreadcrumbLevel.Info);

        var filtrada = PrivacidadDeSentry.FiltrarMigaDePan(original, new SentryHint());

        filtrada.Should().NotBeNull();
        filtrada!.Data.Should().BeNullOrEmpty("la miga que no es HTTP sale sin Data (lista blanca)");
        filtrada.Message.Should().Be("Navegación a /buzones/[correo]", "el mensaje se sigue saneando");
        filtrada.Category.Should().Be("navigation");
        filtrada.Type.Should().Be("navigation");
        filtrada.Level.Should().Be(BreadcrumbLevel.Info);

        var sinMensajeQueSanear = new Breadcrumb("Navegación", "navigation", new Dictionary<string, string> { ["to"] = "/buzones/" + Correo }, "navigation");
        PrivacidadDeSentry.FiltrarMigaDePan(sinMensajeQueSanear, new SentryHint())!.Data
            .Should().BeNullOrEmpty("aunque el mensaje no cambie, los datos no salen");
    }

    [Theory]
    // Con credenciales y un puerto no estándar: el origen conserva el puerto y pierde las credenciales.
    [InlineData("https://usuario:clave@graph.microsoft.com:8443/v1.0/users/" + Correo + "/messages?$top=1", "https://graph.microsoft.com:8443/")]
    // Una URL que no se puede interpretar sale tachada (fallo cerrado).
    [InlineData("/v1.0/users/" + Correo, "[url]")]
    public void La_miga_http_se_queda_con_el_origen_y_descarta_otros_datos(string url, string esperada)
    {
        var original = new Breadcrumb(string.Empty, "http", new Dictionary<string, string>
        {
            ["url"] = url,
            ["method"] = "POST",
            ["status_code"] = "503",
            ["otro"] = Correo,
        }, "http", BreadcrumbLevel.Info);

        var filtrada = PrivacidadDeSentry.FiltrarMigaDePan(original, new SentryHint());

        filtrada!.Data.Should().Equal(new Dictionary<string, string>
        {
            ["url"] = esperada,
            ["method"] = "POST",
            ["status_code"] = "503",
        });
        filtrada.Type.Should().Be("http");
    }

    [Fact]
    public void El_evento_se_queda_con_el_origen_de_su_peticion_y_del_referer_sin_consulta_y_conserva_metodo_y_cabeceras()
    {
        var evento = new SentryEvent();
        evento.Request.Url = "https://app.talveg.test:8443/empresas/" + Guid;
        evento.Request.QueryString = "?q=" + Correo;
        evento.Request.Method = "GET";
        evento.Request.Headers["referer"] = "https://app.talveg.test:8443/buzones/" + Correo;
        evento.Request.Headers["Accept"] = "text/html";

        var filtrado = PrivacidadDeSentry.FiltrarEvento(evento);

        filtrado.Request.Url.Should().Be("https://app.talveg.test:8443/");
        filtrado.Request.QueryString.Should().BeNullOrEmpty();
        filtrado.Request.Method.Should().Be("GET");
        filtrado.Request.Headers.Should().Equal(new Dictionary<string, string>
        {
            ["referer"] = "https://app.talveg.test:8443/",
            ["Accept"] = "text/html",
        });

        var relativa = new SentryEvent();
        relativa.Request.Url = "/empresas/" + Guid;
        PrivacidadDeSentry.FiltrarEvento(relativa).Request.Url.Should().Be("[url]", "fallo cerrado: una URL que no se interpreta no sale");
    }

    // Cabeceras que nunca salen: las de credenciales o sesión, las de IP del proxy, las de clave de un tercero y las
    // propias de la app (Tenant, ticket de entrega y revisión desplegada).
    private static readonly Dictionary<string, string> CabecerasProhibidas = new(StringComparer.Ordinal)
    {
        ["Cookie"] = "sesion=valor-cookie-secreto",
        ["authorization"] = "Bearer token-secreto-de-prueba",
        ["X-Forwarded-For"] = "203.0.113.7",
        ["x-real-ip"] = "198.51.100.9",
        ["X-Api-Key"] = "clave-api-secreta",
        ["Ocp-Apim-Subscription-Key"] = "clave-suscripcion-secreta",
        ["X-Csrf-Token"] = "token-csrf-secreto",
        ["X-Tenant-Beneficiario"] = Guid,
        ["X-Ticket-Entrega"] = "ticket-entrega-secreto",
        ["X-Talveg-Revision"] = "revision-secreta",
    };

    // Las de la lista blanca, con mayúsculas y minúsculas mezcladas: la comparación no las distingue.
    private static readonly Dictionary<string, string> CabecerasPermitidasMezcladas = new(StringComparer.Ordinal)
    {
        ["user-agent"] = "Mozilla/5.0 (prueba)",
        ["ACCEPT"] = "text/html",
        ["Accept-Language"] = "es-ES",
        ["content-TYPE"] = "application/json",
    };

    [Fact]
    public void El_evento_sale_solo_con_las_cabeceras_de_la_lista_blanca_sin_distinguir_mayusculas()
    {
        var evento = new SentryEvent();
        evento.Request.Url = "https://app.talveg.test/empresas/" + Guid;
        evento.Request.Cookies = "sesion=valor-cookie-secreto";
        foreach (var (nombre, valor) in CabecerasProhibidas.Concat(CabecerasPermitidasMezcladas))
            evento.Request.Headers[nombre] = valor;
        evento.Request.Headers["REFERER"] = "https://app.talveg.test/buzones/" + Correo;
        evento.Contexts[Sentry.Protocol.Response.Type] = new Sentry.Protocol.Response { StatusCode = 500 };
        evento.Contexts.Response.Cookies = "sesion=valor-cookie-secreto";
        evento.Contexts.Response.Headers["Set-Cookie"] = "sesion=valor-cookie-secreto";
        evento.Contexts.Response.Headers["x-tenant-efectivo"] = Guid;
        evento.Contexts.Response.Headers["Content-Type"] = "text/html";

        var filtrado = PrivacidadDeSentry.FiltrarEvento(evento);

        filtrado.Request.Headers.Should().Equal(new Dictionary<string, string>(CabecerasPermitidasMezcladas)
        {
            ["REFERER"] = "https://app.talveg.test/",
        });
        filtrado.Request.Cookies.Should().BeNull();
        filtrado.Contexts.Response.Headers.Should().Equal(new Dictionary<string, string> { ["Content-Type"] = "text/html" });
        filtrado.Contexts.Response.Cookies.Should().BeNull();
        filtrado.Contexts.Response.StatusCode.Should().Be(500, "el código de estado se conserva");

        var sinRespuesta = new SentryEvent();
        sinRespuesta.Request.Headers["Cookie"] = "sesion=valor-cookie-secreto";
        PrivacidadDeSentry.FiltrarEvento(sinRespuesta).Contexts.ContainsKey(Sentry.Protocol.Response.Type)
            .Should().BeFalse("el filtro no añade un contexto de respuesta a un evento que no lo traía");
    }

    [Fact]
    public void El_evento_sale_sin_cuerpo_entorno_ni_otros_datos_de_la_peticion_ni_cuerpo_de_la_respuesta()
    {
        var evento = new SentryEvent();
        evento.Request.Url = "https://app.talveg.test/empresas/" + Guid;
        evento.Request.Method = "POST";
        evento.Request.Data = new { correo = Correo, nif = "TEST0002B" };
        evento.Request.Env["SERVER_NAME"] = "maquina-de-prueba";
        evento.Request.Env["SERVER_PORT"] = "8443";
        evento.Request.Other["dato"] = Correo;
        evento.Contexts[Sentry.Protocol.Response.Type] = new Sentry.Protocol.Response { StatusCode = 500, BodySize = 42 };
        evento.Contexts.Response.Data = new { correo = Correo };

        var filtrado = PrivacidadDeSentry.FiltrarEvento(evento);

        filtrado.Request.Data.Should().BeNull("el cuerpo de la petición no sale, venga de donde venga");
        filtrado.Request.Env.Should().BeEmpty("el entorno del servidor no está revisado: no sale");
        filtrado.Request.Other.Should().BeEmpty("los otros datos de la petición no están revisados: no salen");
        filtrado.Request.Method.Should().Be("POST");
        filtrado.Contexts.Response.Data.Should().BeNull("el cuerpo de la respuesta no sale");
        filtrado.Contexts.Response.StatusCode.Should().Be(500);
        filtrado.Contexts.Response.BodySize.Should().Be(42, "el tamaño del cuerpo se conserva para el diagnóstico");
    }

    [Fact]
    public void El_referer_de_la_respuesta_se_queda_con_su_origen()
    {
        var evento = new SentryEvent();
        evento.Contexts[Sentry.Protocol.Response.Type] = new Sentry.Protocol.Response { StatusCode = 502 };
        evento.Contexts.Response.Headers["referer"] = "https://app.talveg.test:8443/buzones/" + Correo + "?q=" + Guid;
        evento.Contexts.Response.Headers["Content-Type"] = "text/html";

        var filtrado = PrivacidadDeSentry.FiltrarEvento(evento);

        filtrado.Contexts.Response.Headers.Should().Equal(new Dictionary<string, string>
        {
            ["referer"] = "https://app.talveg.test:8443/",
            ["Content-Type"] = "text/html",
        });
    }

    [Fact]
    public void Los_canales_de_la_peticion_y_de_la_respuesta_son_los_que_filtrar_evento_trata()
    {
        // Si el SDK añade un canal a la petición o a la respuesta, este test cae hasta que FiltrarEvento lo trate (lista
        // blanca: un canal sin revisar no sale) y se añada aquí.
        static string[] Propiedades(Type tipo) =>
            [.. tipo.GetProperties(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance).Select(p => p.Name).Order(StringComparer.Ordinal)];

        Propiedades(typeof(SentryRequest)).Should().Equal(
            "ApiTarget", "Cookies", "Data", "Env", "Headers", "Method", "Other", "QueryString", "Url");
        Propiedades(typeof(Sentry.Protocol.Response)).Should().Equal(
            "BodySize", "Cookies", "Data", "Headers", "StatusCode");
    }

    [Fact]
    public async Task Con_la_configuracion_real_el_evento_de_la_peticion_del_ambito_sale_solo_con_la_lista_blanca_y_sin_ella_con_todo()
    {
        // Sentry.AspNetCore pone la petición entrante en el ámbito, y el ámbito la copia en cada evento: es la vía por la
        // que una cabecera de la petición llega al SetBeforeSend.
        var configurado = await JsonDeEventoConCabecerasEnElAmbitoAsync(PrivacidadDeSentry.Configurar);
        var control = await JsonDeEventoConCabecerasEnElAmbitoAsync(_ => { });

        // Control: sin la configuración, el SDK 6.7.0 solo tacha el valor de «authorization» ("[Filtered]") y manda el
        // resto, Cookie y X-Forwarded-For incluidas.
        control.Should().Contain("\"authorization\":\"[Filtered]\"");
        foreach (var (nombre, valor) in CabecerasProhibidas)
        {
            control.Should().Contain($"\"{nombre}\":", "control: sin la configuración, el JSON que se enviaría lleva la cabecera");
            configurado.Should().NotContain($"\"{nombre}\":").And.NotContain(valor);
        }

        control.Should().Contain("valor-cookie-secreto", "control: sin la configuración, las cookies del ámbito salen");
        configurado.Should().NotContain("valor-cookie-secreto");
        foreach (var valor in CabecerasProhibidas.Values.Where(v => v != CabecerasProhibidas["authorization"]))
            control.Should().Contain(valor, "control: sin la configuración, el valor sale tal cual");

        foreach (var (nombre, valor) in CabecerasPermitidasMezcladas)
            configurado.Should().Contain(nombre).And.Contain(valor, "la cabecera de la lista blanca se conserva");
    }

    [Fact]
    public async Task Aunque_la_configuracion_encienda_trazas_logs_y_pii_la_configuracion_real_los_apaga_y_sin_ella_no()
    {
        // Como lo traerían appsettings o las variables de entorno Sentry__TracesSampleRate, Sentry__EnableLogs y
        // Sentry__SendDefaultPii; el muestreador, como lo pondría una línea de Program.cs anterior a Configurar.
        var configuracion = new Dictionary<string, string?>
        {
            ["Sentry:TracesSampleRate"] = "1.0",
            ["Sentry:EnableLogs"] = "true",
            ["Sentry:SendDefaultPii"] = "true",
            ["Sentry:MaxRequestBodySize"] = "Always",
            ["Sentry:IncludeActivityData"] = "true",
        };
        static double? Muestrea(TransactionSamplingContext _) => 1.0;

        var control = await OpcionesDelHostAsync(o => o.TracesSampler = Muestrea, configuracion);
        control.TracesSampleRate.Should().Be(1.0, "control: el enlace de la sección «Sentry» enciende las trazas");
        control.EnableLogs.Should().BeTrue("control: el enlace enciende los logs");
        control.SendDefaultPii.Should().BeTrue("control: el enlace enciende los datos personales por defecto");
        control.TracesSampler.Should().NotBeNull();
        control.MaxRequestBodySize.Should().Be(Sentry.Extensibility.RequestSize.Always, "control: el enlace enciende la lectura del cuerpo");
        control.IncludeActivityData.Should().BeTrue("control: el enlace enciende los datos de la Activity");

        var opciones = await OpcionesDelHostAsync(o =>
        {
            o.TracesSampler = Muestrea;
            PrivacidadDeSentry.Configurar(o);
        }, configuracion);

        opciones.TracesSampleRate.Should().BeNull("sin transacciones, que no pasan por SetBeforeSend");
        opciones.TracesSampler.Should().BeNull();
        opciones.EnableLogs.Should().BeFalse("sin logs, que no pasan por SetBeforeSend");
        opciones.SendDefaultPii.Should().BeFalse();
        opciones.MaxRequestBodySize.Should().Be(Sentry.Extensibility.RequestSize.None, "el SDK no lee el cuerpo de la petición entrante");
        opciones.IncludeActivityData.Should().BeFalse("el SDK no copia al evento los datos de la Activity");
    }

    [Fact]
    public void Con_las_opciones_de_asp_net_core_encendidas_la_configuracion_apaga_cuerpo_y_activity()
    {
        var opciones = new SentryAspNetCoreOptions
        {
            MaxRequestBodySize = Sentry.Extensibility.RequestSize.Always,
            IncludeActivityData = true,
        };

        PrivacidadDeSentry.Configurar(opciones);

        opciones.MaxRequestBodySize.Should().Be(Sentry.Extensibility.RequestSize.None);
        opciones.IncludeActivityData.Should().BeFalse();
    }

    [Fact]
    public async Task Con_un_host_real_la_peticion_entrante_con_sentry_trace_muestreada_no_envia_transaccion_y_sin_la_configuracion_si()
    {
        // La traza entrante con sampled=1 («-1» al final) hereda la decisión de muestreo aunque TracesSampleRate sea null.
        var configurado = await TiposDeSobresDeUnaPeticionConTrazaAsync(PrivacidadDeSentry.Configurar);
        var control = await TiposDeSobresDeUnaPeticionConTrazaAsync(_ => { });

        control.Should().Contain("transaction", "control: sin la configuración, la petición entrante con sentry-trace muestreada envía su transacción");
        configurado.Should().NotContain("transaction", "SetBeforeSendTransaction descarta toda transacción");
    }

    [Fact]
    public async Task Con_la_configuracion_real_una_traza_continuada_y_muestreada_no_envia_transaccion_y_sin_ella_si()
    {
        static async Task<List<string>> TiposDeSobres(Action<SentryOptions> configurar)
        {
            var transporte = new TransporteQueAnota();
            using (IniciarSdk(configurar, transporte))
            {
                var contexto = SentrySdk.ContinueTrace(TrazaEntranteMuestreada, null, "GET /empresas/" + Guid, "http.server");
                SentrySdk.StartTransaction(contexto).Finish();
                await SentrySdk.FlushAsync(TimeSpan.FromSeconds(10));
            }

            return await TiposDeElementosAsync(transporte);
        }

        var configurado = await TiposDeSobres(PrivacidadDeSentry.Configurar);
        var control = await TiposDeSobres(_ => { });

        control.Should().Contain("transaction", "control: sin la configuración, la traza continuada y muestreada envía su transacción");
        configurado.Should().NotContain("transaction");
    }

    private const string TrazaEntranteMuestreada = "0123456789abcdef0123456789abcdef-0123456789abcdef-1";

    /// <summary>
    /// Un <c>WebApplication</c> real escuchando en un puerto libre de 127.0.0.1, con <c>UseSentry</c> como lo llama
    /// Program.cs (el middleware de trazas lo registra <c>AutoRegisterTracing</c>, activo por defecto) y un transporte que
    /// solo anota; recibe una petición con <c>sentry-trace</c> muestreada y devuelve el tipo de cada elemento enviado.
    /// </summary>
    private static async Task<List<string>> TiposDeSobresDeUnaPeticionConTrazaAsync(Action<SentryOptions> configurar)
    {
        var transporte = new TransporteQueAnota();
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            EnvironmentName = "Testing",
            ContentRootPath = AppContext.BaseDirectory,
        });
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?> { ["Sentry:Dsn"] = "https://public@sentry.invalid/1" });
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.WebHost.UseSentry(o =>
        {
            o.AutoSessionTracking = false;
            o.SendClientReports = false;
            o.DisableUnobservedTaskExceptionCapture();
            o.Transport = transporte;
            configurar(o);
        });

        await using var app = builder.Build();
        app.MapGet("/empresas/{id}", () => "ok");
        try
        {
            await app.StartAsync();
            using var http = new HttpClient { BaseAddress = new Uri(app.Urls.First()) };
            using var peticion = new HttpRequestMessage(HttpMethod.Get, "/empresas/" + Guid + "?q=" + Correo);
            peticion.Headers.Add("sentry-trace", TrazaEntranteMuestreada);
            (await http.SendAsync(peticion)).EnsureSuccessStatusCode().Dispose();
            await app.StopAsync();
            await SentrySdk.FlushAsync(TimeSpan.FromSeconds(10));
        }
        finally
        {
            if (SentrySdk.IsEnabled)
                SentrySdk.Close();
        }

        return await TiposDeElementosAsync(transporte);
    }

    // El «type» de cada línea JSON de los sobres: la cabecera de cada elemento lo lleva («event», «transaction»…).
    private static async Task<List<string>> TiposDeElementosAsync(TransporteQueAnota transporte)
    {
        List<string> tipos = [];
        foreach (var sobre in transporte.Sobres)
        {
            using var flujo = new MemoryStream();
            await sobre.SerializeAsync(flujo, null);
            foreach (var linea in System.Text.Encoding.UTF8.GetString(flujo.ToArray()).Split('\n', StringSplitOptions.RemoveEmptyEntries))
            {
                try
                {
                    using var json = System.Text.Json.JsonDocument.Parse(linea);
                    if (json.RootElement.ValueKind == System.Text.Json.JsonValueKind.Object
                        && json.RootElement.TryGetProperty("type", out var tipo)
                        && tipo.ValueKind == System.Text.Json.JsonValueKind.String)
                        tipos.Add(tipo.GetString()!);
                }
                catch (System.Text.Json.JsonException)
                {
                    // Una carga que no es JSON no tiene tipo que anotar.
                }
            }
        }

        return tipos;
    }

    [Fact]
    public void Si_un_filtro_lanza_el_descarte_se_cuenta_solo_con_el_tipo_y_la_excepcion_y_si_termina_no()
    {
        var medidas = new ConcurrentQueue<(long Valor, KeyValuePair<string, object?>[] Etiquetas)>();
        using var oyente = new System.Diagnostics.Metrics.MeterListener();
        oyente.InstrumentPublished = (instrumento, o) =>
        {
            if (instrumento.Meter.Name == CaeManager.Application.Common.Observabilidad.NombreOrigen
                && instrumento.Name == PrivacidadDeSentry.NombreMetricaDescartes)
                o.EnableMeasurementEvents(instrumento);
        };
        oyente.SetMeasurementEventCallback<long>((_, valor, etiquetas, _) => medidas.Enqueue((valor, etiquetas.ToArray())));
        oyente.Start();

        const string url = "https://graph.microsoft.com/v1.0/users/" + Correo + "/messages?$top=1";
        const string mensaje = "Mensaje del evento para " + Correo;
        SentryEvent Evento()
        {
            var evento = new SentryEvent { Message = mensaje };
            evento.Request.Url = url;
            return evento;
        }

        PrivacidadDeSentry.FiltrarEventoConFalloCerrado(Evento(), new SentryHint(), (e, _) => e).Should().NotBeNull();
        PrivacidadDeSentry.FiltrarMigaDePanConFalloCerrado(new Breadcrumb(mensaje, "default"), new SentryHint(), PrivacidadDeSentry.FiltrarMigaDePan)
            .Should().NotBeNull();
        medidas.Should().BeEmpty("control: sin excepción no hay descarte que contar");

        PrivacidadDeSentry.FiltrarEventoConFalloCerrado(Evento(), new SentryHint(), (_, _) => throw new InvalidOperationException("roto en " + url + " " + mensaje))
            .Should().BeNull("fallo cerrado: el evento no se envía");
        PrivacidadDeSentry.FiltrarMigaDePanConFalloCerrado(new Breadcrumb(mensaje, "default"), new SentryHint(), (_, _) => throw new ArgumentException("roto en " + url))
            .Should().BeNull("fallo cerrado: la miga no se guarda");

        medidas.Select(m => (m.Valor, Etiquetas: string.Join(";", m.Etiquetas.Select(e => $"{e.Key}={e.Value}"))))
            .Should().Equal(
                (1L, "tipo=evento;excepcion=InvalidOperationException"),
                (1L, "tipo=miga;excepcion=ArgumentException"));
        medidas.SelectMany(m => m.Etiquetas).Select(e => e.Value?.ToString() ?? string.Empty)
            .Should().NotContain(v => v.Contains(Correo) || v.Contains("graph.microsoft.com") || v.Contains("Mensaje") || v.Contains("roto"),
                "la señal no lleva la URL, el mensaje ni nada del evento o de la excepción");
    }

    [Fact]
    public async Task Con_la_configuracion_real_las_migas_del_sdk_salen_sin_urls_ni_correos_en_su_mensaje()
    {
        List<Breadcrumb> migas = [];
        using (IniciarSdk(PrivacidadDeSentry.Configurar))
        {
            SentrySdk.AddBreadcrumb(
                "Sending HTTP request GET https://graph.microsoft.com/v1.0/users/" + Correo + "/messages?$top=1",
                "System.Net.Http.HttpClient.Graph.LogicalHandler");
            using var http = new HttpClient(new SentryHttpMessageHandler(new AnotaCabeceras(new ConcurrentDictionary<string, string[]>())));
            (await http.GetAsync("https://api.dokify.net/v1/employee/" + Guid + "?correo=" + Correo)).Dispose();
            SentrySdk.ConfigureScope(ambito => migas = [.. ambito.Breadcrumbs]);
        }

        migas.Select(m => m.Message).Should().Contain("Sending HTTP request GET https://graph.microsoft.com/")
            .And.Contain("GET https://api.dokify.net/", "control: el manejador real dejó su miga HTTP");
        migas.Select(m => m.Message ?? string.Empty).Should().NotContain(m => m.Contains(Correo) || m.Contains(Guid) || m.Contains('?'));
    }

    [Fact]
    public async Task Con_la_configuracion_real_la_miga_marcada_y_la_sin_marcar_se_quedan_con_el_origen_y_sin_ella_no()
    {
        const string nif = "TEST0002B";
        var configuradas = await MigasHttpAsync(PrivacidadDeSentry.Configurar, nif);
        var sinConfigurar = await MigasHttpAsync(_ => { }, nif);

        sinConfigurar.Select(m => m.Data?.GetValueOrDefault("url") ?? string.Empty)
            .Should().Contain(u => u.Contains("control.invalid/employee/" + nif), "control: sin la configuración, la miga sin marcar lleva la ruta");

        var urls = configuradas.Select(m => m.Data?.GetValueOrDefault("url") ?? string.Empty).ToList();
        urls.Should().Contain("https://control.invalid/", "la miga sin marcar se queda con el origen");
        urls.Should().Contain("https://app.dokify.net/", "la miga de dokify se queda con el esquema y el host");
        configuradas.Should().OnlyContain(m => m.Data != null && m.Data["method"] == "GET" && m.Data["status_code"] == "200",
            "el método y el código de estado se conservan");
        configuradas.SelectMany(m => m.Data!.Values.Append(m.Message ?? string.Empty)).Should().NotContain(v => v.Contains(nif));
    }

    [Fact]
    public async Task Con_la_configuracion_real_el_5xx_de_capture_failed_requests_sale_con_el_origen_y_sin_ella_con_la_ruta()
    {
        const string destino = "https://graph.microsoft.com:8443/v1.0/users/" + Correo + "/messages?$filter=id%20eq%20'" + Guid + "'";
        var (evento, json) = await EventoDe5xxAsync(PrivacidadDeSentry.Configurar, destino);
        var (control, jsonDelControl) = await EventoDe5xxAsync(_ => { }, destino);

        control.Url.Should().Contain("/v1.0/users/" + Correo, "control: sin la configuración, el evento lleva la ruta");
        control.QueryString.Should().Contain("$filter", "control: sin la configuración, el evento lleva la consulta");
        jsonDelControl.Should().Contain(Correo, "control: el JSON que se enviaría lleva el correo de la ruta");

        evento.Url.Should().Be("https://graph.microsoft.com:8443/");
        evento.QueryString.Should().BeNullOrEmpty();
        evento.Method.Should().Be("GET");
        evento.StatusCode.Should().Be(500);
        json.Should().NotContain(Correo).And.NotContain("v1.0/users").And.NotContain(Guid).And.NotContain("$filter",
            "nada de la ruta ni de la consulta llega en el JSON que se enviaría");
    }

    [Fact]
    public async Task Con_el_filtro_de_program_dentro_de_configurar_el_5xx_de_dokify_no_se_envia_y_el_de_otro_host_si()
    {
        var transporte = new TransporteQueAnota();
        using (IniciarSdk(o =>
               {
                   o.CaptureFailedRequests = true;
                   PrivacidadDeSentry.Configurar(o, TrazasSinIdentificadoresEnLaRuta.FiltrarEvento);
               }, transporte))
        {
            using var http = new HttpClient(new SentryHttpMessageHandler(new Responde500()));
            var cliente = new DokifyClient(http, Options.Create(new DokifyOptions()), NullLogger<DokifyClient>.Instance);
            await cliente.ObtenerDocumentosAsync(new CredencialApiConector("token-de-prueba"), ElementoDokify.Trabajador, "TEST0002B", CancellationToken.None);
            await SentrySdk.FlushAsync(TimeSpan.FromSeconds(10));
            transporte.Sobres.Should().BeEmpty("el filtro de Program.cs corre dentro del SetBeforeSend de Configurar");

            (await http.GetAsync("https://control.invalid/employee/TEST0002B/docs")).Dispose();
            await SentrySdk.FlushAsync(TimeSpan.FromSeconds(10));
        }

        transporte.Sobres.Should().ContainSingle("control: el 5xx sin marcar sí se envía");
    }

    [Fact]
    public void Si_el_filtro_de_eventos_lanza_el_evento_no_se_envia()
    {
        var evento = new SentryEvent();
        evento.Request.Url = "https://graph.microsoft.com/v1.0/users/" + Correo;

        PrivacidadDeSentry.FiltrarEventoConFalloCerrado(evento, new SentryHint(), (_, _) => throw new InvalidOperationException())
            .Should().BeNull("fallo cerrado: un evento que no se pudo filtrar no sale");
    }

    [Fact]
    public void Si_el_filtro_de_eventos_termina_el_evento_sale_sin_la_ruta()
    {
        var evento = new SentryEvent();
        evento.Request.Url = "https://graph.microsoft.com/v1.0/users/" + Correo;

        PrivacidadDeSentry.FiltrarEventoConFalloCerrado(evento, new SentryHint(), (e, _) => e)!
            .Request.Url.Should().Be("https://graph.microsoft.com/", "control: sin excepción sale el evento filtrado");
    }

    [Fact]
    public void Si_el_filtro_de_migas_lanza_la_miga_se_descarta()
    {
        var miga = new Breadcrumb("Buzón " + Correo, "default");

        PrivacidadDeSentry.FiltrarMigaDePanConFalloCerrado(miga, new SentryHint(), (_, _) => throw new InvalidOperationException())
            .Should().BeNull("fallo cerrado: una miga que no se pudo filtrar no se guarda");
    }

    [Fact]
    public void Si_el_filtro_de_migas_termina_la_miga_sale_filtrada()
    {
        var miga = new Breadcrumb("Buzón " + Correo, "default");

        PrivacidadDeSentry.FiltrarMigaDePanConFalloCerrado(miga, new SentryHint(), PrivacidadDeSentry.FiltrarMigaDePan)!
            .Message.Should().Be("Buzón [correo]", "control: sin excepción sale lo que devuelve el filtro real");
    }

    [Fact]
    public async Task Con_la_configuracion_real_si_el_filtro_de_program_lanza_el_5xx_no_se_envia_y_sin_ella_sale_con_la_ruta()
    {
        const string destino = "https://graph.microsoft.com/v1.0/users/" + Correo + "/messages";
        static SentryEvent? Lanza(SentryEvent evento, SentryHint pista) => throw new InvalidOperationException("filtro roto");

        var configurado = await SobresDe5xxAsync(o => PrivacidadDeSentry.Configurar(o, Lanza), destino);
        var control = await SobresDe5xxAsync(o => o.SetBeforeSend(Lanza), destino);

        // Control: con un SetBeforeSend que lanza, el SDK envía el evento original, con la ruta de su petición.
        var sobre = control.Should().ContainSingle("control: el SDK envía el evento aunque su BeforeSend lance").Subject;
        using var flujo = new MemoryStream();
        await sobre.SerializeAsync(flujo, null);
        System.Text.Encoding.UTF8.GetString(flujo.ToArray()).Should().Contain("/v1.0/users/" + Correo);

        configurado.Should().BeEmpty("fallo cerrado: el SetBeforeSend de Configurar descarta el evento que no pudo filtrar");
    }

    [Fact]
    public void Sin_la_configuracion_si_el_filtro_de_migas_lanza_el_sdk_descarta_la_miga_y_si_termina_la_guarda()
    {
        // Lo que hace el SDK sin FiltrarMigaDePanConFalloCerrado: hoy ya descarta la miga cuyo BeforeBreadcrumb lanza, y
        // el fallo cerrado propio lo mantiene aunque una versión futura cambie ese comportamiento. Configurar no admite
        // otro filtro de migas, así que su cableado lo fija el test de Architecture.
        static List<Breadcrumb> Migas(Func<Breadcrumb, SentryHint, Breadcrumb?> filtro)
        {
            List<Breadcrumb> migas = [];
            using (IniciarSdk(o => o.SetBeforeBreadcrumb(filtro)))
            {
                SentrySdk.AddBreadcrumb("Buzón " + Correo, "prueba");
                SentrySdk.ConfigureScope(ambito => migas = [.. ambito.Breadcrumbs.Where(m => m.Category == "prueba")]);
            }

            return migas;
        }

        Migas((miga, _) => miga).Select(m => m.Message).Should().Contain("Buzón " + Correo, "control: con un filtro que termina, el SDK guarda la miga");
        Migas((_, _) => throw new InvalidOperationException("filtro roto")).Should().BeEmpty("el SDK descarta la miga si su BeforeBreadcrumb lanza");
    }

    private static async Task<List<Sentry.Protocol.Envelopes.Envelope>> SobresDe5xxAsync(Action<SentryOptions> configurar, string destino)
    {
        var transporte = new TransporteQueAnota();
        using (IniciarSdk(o =>
               {
                   o.CaptureFailedRequests = true;
                   configurar(o);
               }, transporte))
        {
            using var http = new HttpClient(new SentryHttpMessageHandler(new Responde500()));
            (await http.GetAsync(destino)).Dispose();
            await SentrySdk.FlushAsync(TimeSpan.FromSeconds(10));
        }

        return [.. transporte.Sobres];
    }

    private static async Task<List<Breadcrumb>> MigasHttpAsync(Action<SentryOptions> configurar, string nif)
    {
        List<Breadcrumb> migas = [];
        using (IniciarSdk(configurar))
        {
            using var http = new HttpClient(new SentryHttpMessageHandler(new AnotaCabeceras(new ConcurrentDictionary<string, string[]>())));
            var cliente = new DokifyClient(http, Options.Create(new DokifyOptions()), NullLogger<DokifyClient>.Instance);
            await cliente.ObtenerDocumentosAsync(new CredencialApiConector("token-de-prueba"), ElementoDokify.Trabajador, nif, CancellationToken.None);
            (await http.GetAsync("https://control.invalid/employee/" + nif + "/docs")).Dispose();
            SentrySdk.ConfigureScope(ambito => migas = [.. ambito.Breadcrumbs.Where(m => m.Category == "http")]);
        }

        return migas;
    }

    /// <summary>
    /// Un 5xx real a través del <see cref="SentryHttpMessageHandler"/> con <c>CaptureFailedRequests</c>: devuelve el
    /// evento que llega al transporte (el que se enviaría) y el JSON de su sobre.
    /// </summary>
    private static async Task<(EventoEnviado Evento, string Json)> EventoDe5xxAsync(Action<SentryOptions> configurar, string destino)
    {
        var transporte = new TransporteQueAnota();
        using (IniciarSdk(o =>
               {
                   o.CaptureFailedRequests = true;
                   configurar(o);
               }, transporte))
        {
            using var http = new HttpClient(new SentryHttpMessageHandler(new Responde500()));
            (await http.GetAsync(destino)).Dispose();
            await SentrySdk.FlushAsync(TimeSpan.FromSeconds(10));
        }

        var sobre = transporte.Sobres.Should().ContainSingle("el 5xx genera un único evento").Subject;
        using var flujo = new MemoryStream();
        await sobre.SerializeAsync(flujo, null);
        var json = System.Text.Encoding.UTF8.GetString(flujo.ToArray());

        // El sobre es una línea de cabecera y, por elemento, una de cabecera y otra de contenido: el evento es la que
        // lleva «request».
        var evento = json.Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(linea => System.Text.Json.JsonDocument.Parse(linea).RootElement)
            .Single(raiz => raiz.ValueKind == System.Text.Json.JsonValueKind.Object && raiz.TryGetProperty("request", out _));
        var peticion = evento.GetProperty("request");
        return (new EventoEnviado(
            Texto(peticion, "url"), Texto(peticion, "query_string"), Texto(peticion, "method"),
            evento.GetProperty("contexts").GetProperty("response").GetProperty("status_code").GetInt32()), json);

        static string? Texto(System.Text.Json.JsonElement objeto, string clave) =>
            objeto.TryGetProperty(clave, out var valor) ? valor.GetString() : null;
    }

    private sealed record EventoEnviado(string? Url, string? QueryString, string? Method, int StatusCode);

    /// <summary>
    /// Un evento capturado con la petición, sus cookies y todas las cabeceras de prueba en el ámbito, como las deja
    /// Sentry.AspNetCore: devuelve el JSON del único sobre que llega al transporte (el que se enviaría).
    /// </summary>
    private static async Task<string> JsonDeEventoConCabecerasEnElAmbitoAsync(Action<SentryOptions> configurar)
    {
        var transporte = new TransporteQueAnota();
        using (IniciarSdk(configurar, transporte))
        {
            SentrySdk.ConfigureScope(ambito =>
            {
                ambito.Request.Url = "https://app.talveg.test/empresas";
                ambito.Request.Method = "POST";
                ambito.Request.Cookies = "sesion=valor-cookie-secreto";
                foreach (var (nombre, valor) in CabecerasProhibidas.Concat(CabecerasPermitidasMezcladas))
                    ambito.Request.Headers[nombre] = valor;
            });
            SentrySdk.CaptureException(new InvalidOperationException("fallo de prueba"));
            await SentrySdk.FlushAsync(TimeSpan.FromSeconds(10));
        }

        var sobre = transporte.Sobres.Should().ContainSingle("la excepción genera un único evento").Subject;
        using var flujo = new MemoryStream();
        await sobre.SerializeAsync(flujo, null);
        return System.Text.Encoding.UTF8.GetString(flujo.ToArray());
    }

    private static async Task<Dictionary<string, string[]>> CabecerasEnviadasAsync(Action<SentryOptions> configurar)
    {
        var cabeceras = new ConcurrentDictionary<string, string[]>();
        using (IniciarSdk(configurar))
        {
            using var http = new HttpClient(new SentryHttpMessageHandler(new AnotaCabeceras(cabeceras)));
            foreach (var destino in Destinos)
                (await http.GetAsync(destino)).Dispose();
        }

        return new Dictionary<string, string[]>(cabeceras);
    }

    /// <summary>
    /// Un <c>WebApplication</c> real (sin arrancar) con <c>UseSentry</c> como lo llama Program.cs y el DSN y el destino
    /// de la traza en la configuración; devuelve la lista de propagación que resuelve <c>IOptions</c>.
    /// </summary>
    private static async Task<List<string>> ListaDePropagacionDelHostAsync(Action<SentryOptions> configurar)
    {
        var opciones = await OpcionesDelHostAsync(configurar, new Dictionary<string, string?>
        {
            ["Sentry:TracePropagationTargets:0"] = "control.invalid",
        });
        return [.. opciones.TracePropagationTargets.Select(t => t.ToString()!)];
    }

    /// <summary>
    /// Un <c>WebApplication</c> real (sin arrancar) con <c>UseSentry</c> como lo llama Program.cs, el DSN y
    /// <paramref name="configuracion"/> en la sección «Sentry»; devuelve las opciones que resuelve <c>IOptions</c>.
    /// </summary>
    private static async Task<SentryAspNetCoreOptions> OpcionesDelHostAsync(
        Action<SentryOptions> configurar, Dictionary<string, string?> configuracion)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            EnvironmentName = "Testing",
            ContentRootPath = AppContext.BaseDirectory,
        });
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>(configuracion)
        {
            ["Sentry:Dsn"] = "https://public@sentry.invalid/1",
        });
        builder.WebHost.UseSentry(o =>
        {
            o.DisableUnobservedTaskExceptionCapture();
            configurar(o);
        });

        await using var app = builder.Build();
        try
        {
            return app.Services.GetRequiredService<IOptions<SentryAspNetCoreOptions>>().Value;
        }
        finally
        {
            // El host puede dejar iniciado el SDK global: se cierra para que no contamine a las demás pruebas de la colección.
            if (SentrySdk.IsEnabled)
                SentrySdk.Close();
        }
    }

    private static IDisposable IniciarSdk(Action<SentryOptions> configurar, TransporteQueAnota? transporte = null) =>
        SentrySdk.Init(o =>
        {
            o.Dsn = "https://clave@sentry.invalid/1";
            // Una tarea de otra prueba puede finalizar aquí aunque xUnit ejecute la colección en solitario.
            o.DisableUnobservedTaskExceptionCapture();
            o.AutoSessionTracking = false;
            o.SendClientReports = false;
            o.ShutdownTimeout = TimeSpan.Zero;
            // Nada sale a la red: lo que pasa el SetBeforeSend de Configurar llega a este transporte, que solo lo anota.
            o.Transport = transporte ?? new TransporteQueAnota();
            configurar(o);
        });

    private sealed class TransporteQueAnota : Sentry.Extensibility.ITransport
    {
        public ConcurrentQueue<Sentry.Protocol.Envelopes.Envelope> Sobres { get; } = new();

        public Task SendEnvelopeAsync(Sentry.Protocol.Envelopes.Envelope envelope, CancellationToken cancellationToken = default)
        {
            Sobres.Enqueue(envelope);
            return Task.CompletedTask;
        }
    }

    private sealed class DiagnosticoSdkQueAnota : IDiagnosticLogger
    {
        public ConcurrentQueue<string> Mensajes { get; } = new();

        public bool IsEnabled(SentryLevel nivel) => true;

        public void Log(SentryLevel nivel, string mensaje, Exception? excepcion = null, params object?[] argumentos) =>
            Mensajes.Enqueue(mensaje + " " + string.Join(" ", argumentos) + " " + excepcion);
    }

    private sealed class Responde500 : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.InternalServerError) { RequestMessage = request });
    }

    /// <summary>El destino: anota los nombres de las cabeceras de cada petición y contesta 200.</summary>
    private sealed class AnotaCabeceras(ConcurrentDictionary<string, string[]> anotadas) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            anotadas[request.RequestUri!.ToString()] = [.. request.Headers.Select(c => c.Key.ToLowerInvariant())];
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { RequestMessage = request });
        }
    }
}
