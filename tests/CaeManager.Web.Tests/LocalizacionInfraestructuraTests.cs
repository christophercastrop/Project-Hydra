using CaeManager.Domain.Common;
using System.Globalization;
using System.Security.Claims;
using CaeManager.Infrastructure.Identity;
using CaeManager.Web.Components.Account;
using CaeManager.Web.Recursos;
using CaeManager.Web.Services;
using FluentAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Localization;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Logging.Abstractions;
using Opciones = Microsoft.Extensions.Options.Options;

namespace CaeManager.Web.Tests;

/// <summary>
/// Infraestructura de idioma por cuenta (es-ES por defecto, ca-ES soportado):
/// resolución de la cultura de cada petición con las opciones reales de la
/// aplicación (<see cref="CulturaUsuarioCookie.ConfigurarLocalizacion"/>, las
/// mismas que registra Program.cs) sobre el <see cref="RequestLocalizationMiddleware"/>
/// real; la cookie que proyecta <c>ApplicationUser.Idioma</c>; el manejador de
/// <c>POST /cuenta/idioma</c> y su invariante «la cookie nunca se adelanta a
/// la cuenta»; y la resolución de recursos neutral/ca-ES.
///
/// <para>
/// Límite del instrumento: aquí no hay transporte HTTP ni navegador. Que los
/// inicios de sesión reales emitan el <c>Set-Cookie</c> y que el siguiente
/// GET salga en esa cultura lo prueban los E2E (<c>IdiomaPorCuentaTests</c>).
/// </para>
/// </summary>
public class LocalizacionInfraestructuraTests
{
    // La infraestructura ca-ES se prueba con el catalán encendido
    // (Localizacion:CatalanHabilitado); lo que cambia con él apagado —el
    // valor por defecto— tiene su propio bloque más abajo.
    private static readonly OpcionesLocalizacion ConCatalan = new() { CatalanHabilitado = true };
    private static readonly OpcionesLocalizacion SinCatalan = new();

    // ── Resolución de la cultura por petición ─────────────────────────────

    [Fact]
    public async Task Sin_cookie_la_peticion_sale_en_es_ES()
    {
        var (cultura, culturaUi, _) = await ResolverAsync(_ => { });

        cultura.Should().Be("es-ES");
        culturaUi.Should().Be("es-ES");
    }

    [Theory]
    [InlineData("es-ES")]
    [InlineData("ca-ES")]
    public async Task La_cookie_de_cultura_decide_la_cultura_de_la_peticion(string culturaCookie)
    {
        var (cultura, culturaUi, contentLanguage) = await ResolverAsync(peticion =>
            peticion.Headers.Cookie = CabeceraCookie(culturaCookie));

        cultura.Should().Be(culturaCookie);
        culturaUi.Should().Be(culturaCookie);
        contentLanguage.Should().Be(culturaCookie, "Content-Language publica la cultura activa");
    }

    [Fact]
    public async Task Accept_Language_no_sustituye_la_preferencia_de_la_cuenta()
    {
        var (_, culturaUi, _) = await ResolverAsync(peticion =>
            peticion.Headers.AcceptLanguage = "ca-ES,ca;q=0.9");

        culturaUi.Should().Be("es-ES");
    }

    [Fact]
    public async Task La_query_string_no_cambia_la_cultura()
    {
        var (_, culturaUi, _) = await ResolverAsync(peticion =>
            peticion.QueryString = new QueryString("?culture=ca-ES&ui-culture=ca-ES"));

        culturaUi.Should().Be("es-ES");
    }

    [Fact]
    public async Task Una_cultura_no_soportada_en_la_cookie_cae_a_es_ES()
    {
        var (_, culturaUi, _) = await ResolverAsync(peticion =>
            peticion.Headers.Cookie = CabeceraCookie("en-US"));

        culturaUi.Should().Be("es-ES");
    }

    /// <summary>
    /// Program.cs conserva <c>DefaultThreadCurrentCulture = es-ES</c> como
    /// fallback de la ejecución fuera de una petición: no debe impedir que una
    /// petición con cookie ca-ES se ejecute en ca-ES.
    /// </summary>
    [Fact]
    public async Task El_default_global_es_ES_no_impide_que_una_peticion_ca_ES_se_ejecute_en_ca_ES()
    {
        // El default global ya es es-ES: lo fija CulturaDeLaSuite para todo el
        // proceso. Se comprueba, no se vuelve a asignar: es estado del proceso
        // entero, y cambiarlo aquí —aunque se restaure— lo cambia para los tests
        // que corren en paralelo.
        CultureInfo.DefaultThreadCurrentCulture?.Name.Should().Be("es-ES", "precondición: el default global del proceso");
        CultureInfo.DefaultThreadCurrentUICulture?.Name.Should().Be("es-ES", "precondición: el default global del proceso");

        var (cultura, culturaUi, _) = await ResolverAsync(peticion =>
            peticion.Headers.Cookie = CabeceraCookie("ca-ES"));

        cultura.Should().Be("ca-ES");
        culturaUi.Should().Be("ca-ES");
    }

    // ── Catalán apagado (Localizacion:CatalanHabilitado = false) ──────────

    [Fact]
    public async Task Con_el_catalan_apagado_una_cookie_ca_ES_sale_en_es_ES()
    {
        var (cultura, culturaUi, contentLanguage) = await ResolverAsync(peticion =>
            peticion.Headers.Cookie = CabeceraCookie("ca-ES"), SinCatalan);

        cultura.Should().Be("es-ES");
        culturaUi.Should().Be("es-ES");
        contentLanguage.Should().Be("es-ES");
    }

    [Fact]
    public async Task Con_el_catalan_apagado_una_cookie_es_ES_sigue_saliendo_en_es_ES()
    {
        var (_, culturaUi, _) = await ResolverAsync(peticion =>
            peticion.Headers.Cookie = CabeceraCookie("es-ES"), SinCatalan);

        culturaUi.Should().Be("es-ES");
    }

    [Theory]
    [InlineData(false, new[] { "es-ES" })]
    [InlineData(true, new[] { "es-ES", "ca-ES" })]
    public void Las_culturas_activas_dependen_del_interruptor(bool catalanHabilitado, string[] esperadas) =>
        CulturaUsuarioCookie.CulturasActivas(new OpcionesLocalizacion { CatalanHabilitado = catalanHabilitado })
            .Should().Equal(esperadas);

    [Fact]
    public async Task Con_el_catalan_apagado_cambiar_a_ca_ES_se_rechaza_sin_tocar_la_cuenta_ni_la_cookie()
    {
        var usuarioId = Guid.NewGuid();
        var preferencias = new PreferenciasFalsas();
        var contexto = ContextoAutenticado(usuarioId);

        var resultado = await IdiomaEndpoints.CambiarAsync(
            "ca-ES", "/", contexto, preferencias, Textos(), SinCatalan, NullLogger.Instance);

        resultado.Should().BeOfType<BadRequest>();
        preferencias.IntentosDeGuardado.Should().Be(0, "la preferencia guardada no se toca");
        contexto.Response.Headers.SetCookie.Should().BeEmpty();
    }

    [Fact]
    public async Task Con_el_catalan_apagado_cambiar_a_es_ES_sigue_funcionando()
    {
        var usuarioId = Guid.NewGuid();
        var preferencias = new PreferenciasFalsas();
        var contexto = ContextoAutenticado(usuarioId);

        var resultado = await IdiomaEndpoints.CambiarAsync(
            "es-ES", "/", contexto, preferencias, Textos(), SinCatalan, NullLogger.Instance);

        resultado.Should().BeOfType<RedirectHttpResult>();
        preferencias.Guardados.Should().ContainSingle().Which.Should().Be(IdiomaPreferido.Espanol);
        UnicoSetCookie(contexto).Should().StartWith(".AspNetCore.Culture=c%3Des-ES%7Cuic%3Des-ES;");
    }

    [Theory]
    [InlineData("/?desde=login", "/")]
    [InlineData("/clientes?a=1&desde=login", "/clientes?a=1")]
    [InlineData("/documentos", "/documentos")]
    public async Task Cambiar_de_idioma_vuelve_sin_la_marca_de_un_solo_uso_del_login(string returnUrl, string esperado)
    {
        var usuarioId = Guid.NewGuid();
        var preferencias = new PreferenciasFalsas();
        var contexto = ContextoAutenticado(usuarioId);

        var resultado = await IdiomaEndpoints.CambiarAsync(
            "es-ES", returnUrl, contexto, preferencias, Textos(), SinCatalan, NullLogger.Instance);

        resultado.Should().BeOfType<RedirectHttpResult>().Which.Url.Should().Be(esperado);
    }

    // ── Cookie de cultura ─────────────────────────────────────────────────

    [Theory]
    [InlineData(IdiomaPreferido.Espanol, "es-ES")]
    [InlineData(IdiomaPreferido.Catalan, "ca-ES")]
    public void La_correspondencia_idioma_cultura_es_de_ida_y_vuelta(IdiomaPreferido idioma, string cultura)
    {
        CulturaUsuarioCookie.ACultura(idioma).Should().Be(cultura);
        CulturaUsuarioCookie.IntentarDesdeCultura(cultura, out var deVuelta).Should().BeTrue();
        deVuelta.Should().Be(idioma);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("ca")]
    [InlineData("ca-es")]
    [InlineData("en-US")]
    [InlineData("fr-FR")]
    public void Solo_las_culturas_soportadas_pasan_la_lista_blanca(string? cultura) =>
        CulturaUsuarioCookie.IntentarDesdeCultura(cultura, out _).Should().BeFalse();

    [Fact]
    public void Escribir_emite_una_cookie_persistente_con_Path_raiz_HttpOnly_y_Lax()
    {
        var contexto = new DefaultHttpContext();

        CulturaUsuarioCookie.Escribir(contexto, IdiomaPreferido.Catalan);

        var setCookie = UnicoSetCookie(contexto);
        setCookie.Should().StartWith(".AspNetCore.Culture=c%3Dca-ES%7Cuic%3Dca-ES;");
        setCookie.Should().Contain("path=/");
        setCookie.Should().Contain("httponly");
        setCookie.Should().Contain("samesite=lax");

        // Persistente: con fecha de caducidad a un año vista, no de sesión.
        var caducidad = ExtraerCaducidad(setCookie);
        caducidad.Should().NotBeNull("una cookie sin expires es de sesión y se pierde al cerrar el navegador");
        caducidad!.Value.Should().BeCloseTo(DateTimeOffset.UtcNow.AddDays(365), TimeSpan.FromMinutes(5));
    }

    [Fact]
    public void Eliminar_expira_la_cookie_con_el_mismo_Path_con_el_que_se_escribio()
    {
        var contexto = new DefaultHttpContext();

        CulturaUsuarioCookie.Eliminar(contexto);

        var setCookie = UnicoSetCookie(contexto);
        setCookie.Should().StartWith(".AspNetCore.Culture=;");
        setCookie.Should().Contain("path=/");
        ExtraerCaducidad(setCookie).Should().BeBefore(DateTimeOffset.UtcNow);
    }

    // ── POST /cuenta/idioma ───────────────────────────────────────────────

    [Fact]
    public async Task Cambiar_persiste_el_idioma_y_solo_entonces_escribe_la_cookie()
    {
        var usuarioId = Guid.NewGuid();
        var preferencias = new PreferenciasFalsas();
        var contexto = ContextoAutenticado(usuarioId);

        var resultado = await IdiomaEndpoints.CambiarAsync(
            "ca-ES", "/documentos?pestana=pendientes", contexto, preferencias, Textos(), ConCatalan, NullLogger.Instance);

        preferencias.Guardados.Should().ContainSingle().Which.Should().Be(IdiomaPreferido.Catalan);
        preferencias.Cuentas.Should().ContainSingle().Which.Should().Be(usuarioId, "solo se escribe la cuenta de la sesión");
        resultado.Should().BeOfType<RedirectHttpResult>().Which.Url.Should().Be("/documentos?pestana=pendientes");
        UnicoSetCookie(contexto).Should().StartWith(".AspNetCore.Culture=c%3Dca-ES%7Cuic%3Dca-ES;");
    }

    [Fact]
    public async Task Un_returnUrl_externo_se_sanea_a_la_raiz()
    {
        var usuarioId = Guid.NewGuid();
        var contexto = ContextoAutenticado(usuarioId);

        var resultado = await IdiomaEndpoints.CambiarAsync(
            "ca-ES", "//atacante.example", contexto, new PreferenciasFalsas(), Textos(), ConCatalan, NullLogger.Instance);

        resultado.Should().BeOfType<RedirectHttpResult>().Which.Url.Should().Be("/");
    }

    [Fact]
    public async Task Un_idioma_fuera_de_la_lista_blanca_se_rechaza_sin_tocar_la_cuenta_ni_la_cookie()
    {
        var usuarioId = Guid.NewGuid();
        var preferencias = new PreferenciasFalsas();
        var contexto = ContextoAutenticado(usuarioId);

        var resultado = await IdiomaEndpoints.CambiarAsync(
            "en-US", "/", contexto, preferencias, Textos(), ConCatalan, NullLogger.Instance);

        resultado.Should().BeOfType<BadRequest>();
        preferencias.IntentosDeGuardado.Should().Be(0);
        contexto.Response.Headers.SetCookie.Should().BeEmpty();
    }

    [Fact]
    public async Task Sin_usuario_autenticado_no_se_toca_nada()
    {
        var usuarioId = Guid.NewGuid();
        var preferencias = new PreferenciasFalsas();
        var contexto = new DefaultHttpContext();

        var resultado = await IdiomaEndpoints.CambiarAsync(
            "ca-ES", "/", contexto, preferencias, Textos(), ConCatalan, NullLogger.Instance);

        resultado.Should().BeOfType<UnauthorizedHttpResult>();
        preferencias.IntentosDeGuardado.Should().Be(0);
        contexto.Response.Headers.SetCookie.Should().BeEmpty();
    }

    /// <summary>La escritura real y su reintento se miden en <c>PreferenciasCuentaPropiaTests</c>.</summary>
    [Theory]
    [InlineData(ResultadoEscrituraCuenta.Conflicto)]
    [InlineData(ResultadoEscrituraCuenta.CuentaNoVisible)]
    [InlineData(ResultadoEscrituraCuenta.NoPermitida)]
    public async Task Si_la_cuenta_no_llega_a_guardarse_no_hay_cookie_ni_respuesta_de_exito(ResultadoEscrituraCuenta fallo)
    {
        var usuarioId = Guid.NewGuid();
        var preferencias = new PreferenciasFalsas { Resultado = fallo };
        var contexto = ContextoAutenticado(usuarioId);

        var resultado = await IdiomaEndpoints.CambiarAsync(
            "ca-ES", "/", contexto, preferencias, Textos(), ConCatalan, NullLogger.Instance);

        preferencias.IntentosDeGuardado.Should().Be(1, "el reintento vive en el puerto, no se duplica aquí");
        preferencias.Guardados.Should().BeEmpty();
        contexto.Response.Headers.SetCookie.Should().BeEmpty();
        resultado.Should().NotBeOfType<RedirectHttpResult>();
        resultado.Should().BeAssignableTo<IStatusCodeHttpResult>()
            .Which.StatusCode.Should().Be(StatusCodes.Status409Conflict);
    }

    [Fact]
    public async Task La_cookie_no_se_escribe_antes_de_que_termine_la_escritura()
    {
        var usuarioId = Guid.NewGuid();
        var contexto = ContextoAutenticado(usuarioId);
        var cookiesAlGuardar = -1;
        var preferencias = new PreferenciasFalsas { AlGuardar = () => cookiesAlGuardar = contexto.Response.Headers.SetCookie.Count };

        await IdiomaEndpoints.CambiarAsync("ca-ES", "/", contexto, preferencias, Textos(), ConCatalan, NullLogger.Instance);

        cookiesAlGuardar.Should().Be(0, "la cookie nunca se adelanta a la cuenta");
        UnicoSetCookie(contexto).Should().Contain("ca-ES");
    }

    [Fact]
    public async Task Un_fallo_de_la_escritura_sube_sin_escribir_la_cookie()
    {
        var usuarioId = Guid.NewGuid();
        var contexto = ContextoAutenticado(usuarioId);
        var preferencias = new PreferenciasFalsas { AlGuardar = () => throw new InvalidOperationException("rechazada") };

        var acto = () => IdiomaEndpoints.CambiarAsync("ca-ES", "/", contexto, preferencias, Textos(), ConCatalan, NullLogger.Instance);

        await acto.Should().ThrowAsync<InvalidOperationException>();
        contexto.Response.Headers.SetCookie.Should().BeEmpty();
    }

    // ── Recursos neutral / ca-ES ──────────────────────────────────────────

    [Fact]
    public void TextosComunes_tiene_recurso_satelite_ca_ES_incrustado()
    {
        var satelite = typeof(TextosComunes).Assembly.GetSatelliteAssembly(new CultureInfo("ca-ES"));

        satelite.GetManifestResourceNames().Should().Contain("CaeManager.Web.Recursos.TextosComunes.ca-ES.resources");
    }

    [Theory]
    [InlineData("es-ES", "Volver")]
    [InlineData("ca-ES", "Tornar")]
    public void TextosComunes_resuelve_sus_claves_en_cada_cultura_soportada(string cultura, string esperado)
    {
        var culturaUiPrevia = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentUICulture = new CultureInfo(cultura);

            var texto = Textos()["Volver"];

            texto.ResourceNotFound.Should().BeFalse();
            texto.Value.Should().Be(esperado);
        }
        finally
        {
            CultureInfo.CurrentUICulture = culturaUiPrevia;
        }
    }

    // ── Ayudas ────────────────────────────────────────────────────────────

    private static async Task<(string Cultura, string CulturaUi, string? ContentLanguage)> ResolverAsync(
        Action<HttpRequest> preparar, OpcionesLocalizacion? localizacion = null)
    {
        var opciones = new RequestLocalizationOptions();
        CulturaUsuarioCookie.ConfigurarLocalizacion(opciones, localizacion ?? ConCatalan);

        string? cultura = null, culturaUi = null;
        var middleware = new RequestLocalizationMiddleware(
            _ =>
            {
                cultura = CultureInfo.CurrentCulture.Name;
                culturaUi = CultureInfo.CurrentUICulture.Name;
                return Task.CompletedTask;
            },
            Opciones.Create(opciones),
            NullLoggerFactory.Instance);

        var contexto = new DefaultHttpContext();
        preparar(contexto.Request);
        await middleware.Invoke(contexto);

        return (cultura!, culturaUi!, contexto.Response.Headers.ContentLanguage.ToString());
    }

    private static string CabeceraCookie(string cultura) =>
        $"{CookieRequestCultureProvider.DefaultCookieName}=" +
        Uri.EscapeDataString(CookieRequestCultureProvider.MakeCookieValue(new RequestCulture(cultura, cultura)));

    // Formato de SetCookieHeaderValue: atributos en minúsculas ("path=/; httponly").
    private static string UnicoSetCookie(HttpContext contexto) =>
        contexto.Response.Headers.SetCookie.Should().ContainSingle().Subject!;

    private static DateTimeOffset? ExtraerCaducidad(string setCookie)
    {
        var atributo = setCookie.Split(';').Select(p => p.Trim())
            .FirstOrDefault(p => p.StartsWith("expires=", StringComparison.OrdinalIgnoreCase));
        return atributo is null ? null : DateTimeOffset.Parse(atributo["expires=".Length..], CultureInfo.InvariantCulture);
    }

    private static IStringLocalizer<TextosComunes> Textos() =>
        new StringLocalizer<TextosComunes>(new ResourceManagerStringLocalizerFactory(
            Opciones.Create(new LocalizationOptions()), NullLoggerFactory.Instance));

    private static DefaultHttpContext ContextoAutenticado(Guid usuarioId) => new()
    {
        User = new ClaimsPrincipal(new ClaimsIdentity(
            [new Claim(ClaimTypes.NameIdentifier, usuarioId.ToString())], "Prueba")),
    };

    /// <summary>El puerto con su resultado controlado: anota qué idioma quedaría guardado.</summary>
    private sealed class PreferenciasFalsas : IPreferenciasCuentaPropia
    {
        public ResultadoEscrituraCuenta Resultado { get; init; } = ResultadoEscrituraCuenta.Guardada;
        public Action? AlGuardar { get; init; }
        public int IntentosDeGuardado { get; private set; }
        public List<IdiomaPreferido> Guardados { get; } = [];
        public List<Guid> Cuentas { get; } = [];

        public Task<ResultadoEscrituraCuenta> GuardarIdiomaAsync(Guid usuarioId, IdiomaPreferido idioma, CancellationToken ct = default)
        {
            IntentosDeGuardado++;
            Cuentas.Add(usuarioId);
            AlGuardar?.Invoke();
            if (Resultado == ResultadoEscrituraCuenta.Guardada)
                Guardados.Add(idioma);

            return Task.FromResult(Resultado);
        }

        public Task<PreferenciasDeCuenta?> ObtenerAsync(Guid usuarioId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<ResultadoEscrituraCuenta> GuardarTemaAsync(Guid usuarioId, TemaPreferido tema, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<ResultadoEscrituraCuenta> RegistrarActividadAsync(Guid usuarioId, DateTime instanteUtc, CancellationToken ct = default) => throw new NotSupportedException();
    }
}
