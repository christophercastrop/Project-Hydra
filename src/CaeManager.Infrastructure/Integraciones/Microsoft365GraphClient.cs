using System.Diagnostics;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using CaeManager.Application.Common;
using CaeManager.Application.Comunicaciones;
using CaeManager.Application.Integraciones;
using CaeManager.Domain.Comunicaciones;
using CaeManager.Domain.Common;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Polly.Timeout;

namespace CaeManager.Infrastructure.Integraciones;

/// <summary>
/// Adaptador concreto de Microsoft 365 (ver Project-Hydra-Negocio/tecnico/ARQUITECTURA-INTEGRACIONES.md §
/// 5/12) — flujo delegado (authorization code + offline_access), no
/// client-credentials como <c>GraphEmailService</c>: aquí no hay "el propio
/// buzón de Hydra", cada <c>ConexionIntegracion</c> es el buzón real de un
/// cliente distinto, consentido por su propio administrador. Las llamadas
/// sobre el buzón propio de quien consintió usan <c>/me/...</c> (resuelto por
/// el token, no por un UPN en la URL); las de un buzón compartido usan
/// <c>/users/{dirección}/...</c> con el token de aplicación del directorio
/// (<see cref="ObtenerTokenAplicacionAsync"/>; ver <see cref="RutaBuzon"/>).
/// </summary>
public class Microsoft365GraphClient(
    HttpClient httpClient,
    IOptions<Microsoft365GraphOptions> opciones,
    ILogger<Microsoft365GraphClient> logger,
    TimeProvider? reloj = null) : IMicrosoft365GraphClient
{
    private readonly TimeProvider _reloj = reloj ?? TimeProvider.System;
    private const string EndpointAutorizacion = "https://login.microsoftonline.com/common/oauth2/v2.0/authorize";
    private const string EndpointToken = "https://login.microsoftonline.com/common/oauth2/v2.0/token";
    // Solo el buzón propio de quien consiente. Los buzones compartidos no van por aquí: usan el
    // token de aplicación del directorio (ObtenerTokenAplicacionAsync), acotado en Exchange.
    // Refresco: la lista que ya tenían las conexiones guardadas. Con refresh_token el scope debe ser un subconjunto
    // de lo concedido, así que no se le añade User.Read, que solo hace falta en el alta (/me).
    internal const string ScopesRefresco =
        "offline_access https://graph.microsoft.com/Mail.Read https://graph.microsoft.com/Mail.Send";

    // Autorización y canje: ObtenerBuzonEmailAsync lee /me?$select=mail,userPrincipalName y Graph responde 403 sin User.Read.
    internal const string ScopesDelegados = ScopesRefresco + " https://graph.microsoft.com/User.Read";

    private const string ScopeAplicacion = "https://graph.microsoft.com/.default";

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, TokenAplicacionGraphDto> TokensAplicacion = new();

    private const string RaizGraph = "https://graph.microsoft.com/v1.0/";

    // Un solo plazo para todas las continuaciones, equivalente a un intento HTTP y la lectura de su cuerpo.
    // El sondeo atiende a los Tenants propietarios en serie y cada página puede traer un cursor distinto.
    private static readonly TimeSpan PlazoContinuacionesAdjuntos = TimeSpan.FromMinutes(1);

    // Máximo permitido por Graph para suscripciones sobre mensajes de
    // correo (~2.94 días) — ver RenovacionSuscripcionWebhookHostedService,
    // que renueva bastante antes de que esto expire.
    private static readonly TimeSpan DuracionMaximaSuscripcion = TimeSpan.FromMinutes(4230);

    public string ConstruirUrlAutorizacion(string redirectUri, string state)
    {
        var query = new Dictionary<string, string?>
        {
            ["client_id"] = opciones.Value.ClientId,
            ["response_type"] = "code",
            ["redirect_uri"] = redirectUri,
            ["response_mode"] = "query",
            ["scope"] = ScopesDelegados,
            ["state"] = state,
        };

        return $"{EndpointAutorizacion}?{string.Join('&', query.Select(kv => $"{kv.Key}={Uri.EscapeDataString(kv.Value ?? string.Empty)}"))}";
    }

    public async Task<Result<TokensGraphDto>> IntercambiarCodigoPorTokensAsync(
        string code, string redirectUri, CancellationToken cancellationToken)
    {
        var contenido = new Dictionary<string, string>
        {
            ["grant_type"] = "authorization_code",
            ["code"] = code,
            ["redirect_uri"] = redirectUri,
            ["scope"] = ScopesDelegados,
        };

        var credencial = AgregarCredencialDeCliente(contenido, EndpointToken);
        if (credencial.EsFallido)
            return Result.Fallo<TokensGraphDto>(credencial.Error);

        return await PedirTokensAsync(contenido, cancellationToken);
    }

    public async Task<Result<TokensGraphDto>> RefrescarTokensAsync(string refreshToken, CancellationToken cancellationToken)
    {
        var contenido = new Dictionary<string, string>
        {
            ["grant_type"] = "refresh_token",
            ["refresh_token"] = refreshToken,
            ["scope"] = ScopesRefresco,
        };

        var credencial = AgregarCredencialDeCliente(contenido, EndpointToken);
        if (credencial.EsFallido)
            return Result.Fallo<TokensGraphDto>(credencial.Error);

        return await PedirTokensAsync(contenido, cancellationToken);
    }

    public async Task<Result<TokenAplicacionGraphDto>> ObtenerTokenAplicacionAsync(string directorioId, CancellationToken cancellationToken)
    {
        // El identificador va en la ruta del endpoint: solo un GUID, para que no pueda apuntar a otro
        // sitio ni a /common u /organizations (que no admiten client credentials con sentido aquí).
        if (!Guid.TryParse(directorioId, out var directorio) || directorio == Guid.Empty)
            return Result.Fallo<TokenAplicacionGraphDto>(Error.Crear(
                "Integraciones.Microsoft365.DirectorioInvalido", "El directorio de Microsoft no es válido."));

        // Un token por directorio para todos sus buzones compartidos: sin esta caché cada lectura, envío o
        // notificación pediría uno nuevo a Entra. Se descarta cinco minutos antes de caducar.
        var claveCache = $"{opciones.Value.ClientId}|{directorio:D}";
        if (TokensAplicacion.TryGetValue(claveCache, out var cacheado) && cacheado.ExpiraUtc > DateTime.UtcNow.AddMinutes(5))
            return Result.Exito(cacheado);

        var endpoint = $"https://login.microsoftonline.com/{directorio:D}/oauth2/v2.0/token";
        var contenido = new Dictionary<string, string>
        {
            ["grant_type"] = "client_credentials",
            ["scope"] = ScopeAplicacion,
        };

        var credencial = AgregarCredencialDeCliente(contenido, endpoint);
        if (credencial.EsFallido)
            return Result.Fallo<TokenAplicacionGraphDto>(credencial.Error);

        using var peticion = new HttpRequestMessage(HttpMethod.Post, endpoint) { Content = new FormUrlEncodedContent(contenido) };
        try
        {
            using var respuesta = await httpClient.EnviarConPlazoDeCuerpoAsync(peticion, _reloj, cancellationToken);
            if (!respuesta.IsSuccessStatusCode)
            {
                var cuerpoError = await respuesta.Content.ReadAsStringAsync(cancellationToken);
                logger.LogError(
                    "Microsoft Entra ID devolvió {StatusCode} al pedir un token de aplicación: {CodigoError}",
                    (int)respuesta.StatusCode, CodigoErrorGraph.Extraer(cuerpoError));
                return Result.Fallo<TokenAplicacionGraphDto>(EsRespuestaTransitoria(respuesta.StatusCode)
                    ? ConEsperaPedida(ErrorTransitorio, respuesta)
                    : Error.Crear("Integraciones.Microsoft365.ErrorAutenticacion", "No pudimos autenticar con Microsoft."));
            }

            // Un 200 con JSON válido pero sin el token no es un rechazo de Entra (que respondería 4xx): es una respuesta
            // incompleta, como una ilegible, y se reintenta sin pasar la conexión a ConError.
            var cuerpo = await respuesta.Content.ReadFromJsonAsync<RespuestaTokenGraph>(cancellationToken);
            if (string.IsNullOrWhiteSpace(cuerpo?.AccessToken))
            {
                logger.LogError("Microsoft Entra ID devolvió un 200 sin access_token al pedir un token de aplicación.");
                return Result.Fallo<TokenAplicacionGraphDto>(ErrorTransitorio);
            }

            // La concesión de Entra y la de Exchange se suman: con un permiso de aplicación de buzón en Entra el
            // token abre todos los buzones del directorio y el ámbito de RBAC for Applications deja de acotar
            // nada. Esos permisos viajan en el claim «roles»; los de Exchange no. Este flujo no necesita ninguno
            // de Entra, así que cualquiera hace fallar cerrado.
            if (TokenAplicacion.TienePermisosDeEntraOEsIlegible(cuerpo.AccessToken))
            {
                logger.LogError(
                    "El token de aplicación del directorio {Directorio} trae permisos de aplicación concedidos en Entra: no se usa.", directorio);
                return Result.Fallo<TokenAplicacionGraphDto>(Error.Crear(
                    "Integraciones.Microsoft365.PermisoSinAcotar",
                    "La aplicación tiene en ese directorio permisos de aplicación concedidos en Entra que no acota Exchange: el administrador debe retirarlos."));
            }

            var token = new TokenAplicacionGraphDto(cuerpo.AccessToken, DateTime.UtcNow.AddSeconds(cuerpo.ExpiresIn ?? 3600));
            TokensAplicacion[claveCache] = token;
            return Result.Exito(token);
        }
        catch (HttpRequestException ex)
        {
            logger.LogError("Fallo de red al pedir un token de aplicación a Microsoft Entra ID. {Diagnostico}", DiagnosticoExcepcion.Describir(ex));
            return Result.Fallo<TokenAplicacionGraphDto>(Error.Crear("Integraciones.Microsoft365.ErrorRed", "No pudimos conectar con Microsoft."));
        }
        catch (Exception ex) when (TiempoAgotadoDeProveedor.Es(ex, cancellationToken))
        {
            logger.LogError("Microsoft Entra ID no respondió a tiempo al pedir un token de aplicación. {Diagnostico}", DiagnosticoExcepcion.Describir(ex));
            return Result.Fallo<TokenAplicacionGraphDto>(ErrorTiempoAgotado);
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException or InvalidOperationException)
        {
            // Un 200 ilegible no es un rechazo de Entra: se reintenta.
            logger.LogError("Microsoft Entra ID devolvió una respuesta ilegible al pedir un token de aplicación. {Diagnostico}", DiagnosticoExcepcion.Describir(ex));
            return Result.Fallo<TokenAplicacionGraphDto>(ErrorTransitorio);
        }
    }

    /// <summary>
    /// Añade al cuerpo del canje la credencial con la que el App Registration se
    /// autentica: un aserto firmado con certificado (P44b) si hay certificado
    /// configurado, o el <c>client_secret</c> de siempre si no. Nunca las dos a la
    /// vez: con certificado, el secreto no se envía aunque también esté configurado.
    /// Se genera un aserto NUEVO en cada llamada (<c>jti</c> único): Entra rechaza la
    /// reutilización de un mismo aserto.
    /// </summary>
    private Result AgregarCredencialDeCliente(Dictionary<string, string> contenido, string endpointToken)
    {
        var config = opciones.Value;
        contenido["client_id"] = config.ClientId!;

        // Migración a medias: no se cae en silencio al secreto aunque alguien invoque
        // el cliente sin pasar por EstaConfigurado.
        if (config.CertificadoIncompleto)
        {
            logger.LogError("Certificado de cliente de Microsoft 365 incompleto: hay que informar CertificadoRuta y ClavePrivadaRuta a la vez.");
            return Result.Fallo(Error.Crear(
                "Integraciones.Microsoft365.ErrorAutenticacion", "No pudimos autenticar con Microsoft."));
        }

        if (!config.UsaCertificado)
        {
            contenido["client_secret"] = config.ClientSecret!;
            return Result.Exito();
        }

        var aserto = AsertoClienteMicrosoft365.Crear(
            config.ClientId!, endpointToken, config.CertificadoRuta!, config.ClavePrivadaRuta!, DateTimeOffset.UtcNow);
        if (aserto.EsFallido)
        {
            logger.LogError("No se pudo generar el aserto de cliente de Microsoft 365 con el certificado configurado: {Codigo}.", aserto.Error.Codigo);
            return Result.Fallo(Error.Crear(
                "Integraciones.Microsoft365.ErrorAutenticacion", "No pudimos autenticar con Microsoft."));
        }

        contenido["client_assertion_type"] = AsertoClienteMicrosoft365.TipoAserto;
        contenido["client_assertion"] = aserto.Valor;
        return Result.Exito();
    }

    private async Task<Result<TokensGraphDto>> PedirTokensAsync(
        Dictionary<string, string> contenido, CancellationToken cancellationToken)
    {
        using var peticion = new HttpRequestMessage(HttpMethod.Post, EndpointToken) { Content = new FormUrlEncodedContent(contenido) };

        try
        {
            using var respuesta = await httpClient.EnviarConPlazoDeCuerpoAsync(peticion, _reloj, cancellationToken);
            if (!respuesta.IsSuccessStatusCode)
            {
                var cuerpoError = await respuesta.Content.ReadAsStringAsync(cancellationToken);
                logger.LogError("Microsoft Entra ID devolvió {StatusCode} al canjear tokens: {CodigoError}", (int)respuesta.StatusCode, CodigoErrorGraph.Extraer(cuerpoError));
                return Result.Fallo<TokensGraphDto>(EsRespuestaTransitoria(respuesta.StatusCode)
                    ? ConEsperaPedida(ErrorTransitorio, respuesta)
                    : Error.Crear("Integraciones.Microsoft365.ErrorAutenticacion", "No pudimos autenticar con Microsoft."));
            }

            // Un 200 con JSON válido pero sin alguno de los dos tokens no es un rechazo de Entra (que respondería 4xx):
            // es una respuesta incompleta, como una ilegible, y se reintenta sin pasar la conexión a ConError.
            var cuerpo = await respuesta.Content.ReadFromJsonAsync<RespuestaTokenGraph>(cancellationToken);
            if (string.IsNullOrWhiteSpace(cuerpo?.AccessToken) || string.IsNullOrWhiteSpace(cuerpo.RefreshToken))
            {
                logger.LogError("Microsoft Entra ID devolvió un 200 sin access_token o sin refresh_token al canjear tokens.");
                return Result.Fallo<TokensGraphDto>(ErrorTransitorio);
            }

            // expires_in casi siempre viaja (Entra ID lo manda de serie), pero
            // ante su ausencia se asume el mínimo típico de Graph (1 h) en vez
            // de fallar el canje por un campo que no es indispensable.
            var expiraUtc = DateTime.UtcNow.AddSeconds(cuerpo.ExpiresIn ?? 3600);

            // El directorio de quien inició sesión es el claim «tid» del access token que Entra devuelve en ESTA
            // respuesta del endpoint de tokens (los scopes no piden openid, así que no hay id_token). Se lee sin
            // validar la firma por el mismo motivo que TokenAplicacion: el token llega directamente de Entra por
            // TLS en respuesta a nuestra petición. Nunca sale del navegador, de «state» ni de la query del callback.
            return Result.Exito(new TokensGraphDto(
                cuerpo.AccessToken, cuerpo.RefreshToken, expiraUtc, TokenAplicacion.LeerDirectorio(cuerpo.AccessToken)));
        }
        catch (HttpRequestException ex)
        {
            logger.LogError("Fallo de red al canjear tokens con Microsoft Entra ID. {Diagnostico}", DiagnosticoExcepcion.Describir(ex));
            return Result.Fallo<TokensGraphDto>(Error.Crear("Integraciones.Microsoft365.ErrorRed", "No pudimos conectar con Microsoft."));
        }
        catch (Exception ex) when (TiempoAgotadoDeProveedor.Es(ex, cancellationToken))
        {
            logger.LogError("Microsoft Entra ID no respondió a tiempo al canjear tokens. {Diagnostico}", DiagnosticoExcepcion.Describir(ex));
            return Result.Fallo<TokensGraphDto>(ErrorTiempoAgotado);
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException or InvalidOperationException)
        {
            // Un 200 con un cuerpo ilegible (JSON roto o charset inválido) no es un rechazo de Entra: se reintenta.
            logger.LogError("Microsoft Entra ID devolvió una respuesta de tokens ilegible. {Diagnostico}", DiagnosticoExcepcion.Describir(ex));
            return Result.Fallo<TokensGraphDto>(ErrorTransitorio);
        }
    }

    public async Task<Result<string>> ObtenerBuzonEmailAsync(string accessToken, CancellationToken cancellationToken)
    {
        using var peticion = NuevaPeticionGraph(HttpMethod.Get, "https://graph.microsoft.com/v1.0/me?$select=mail,userPrincipalName", accessToken);

        try
        {
            using var respuesta = await EnviarPeticionGraphAsync(peticion, cancellationToken);
            if (!respuesta.IsSuccessStatusCode)
            {
                // 401/403 con el token delegado: Microsoft no concedió los permisos que pide TALVEG. El alta lo explica aparte
                // (se clasifica por estado HTTP, nunca por el texto que devuelva Microsoft).
                return Result.Fallo<string>(respuesta.StatusCode is System.Net.HttpStatusCode.Unauthorized or System.Net.HttpStatusCode.Forbidden
                    ? Error.Crear(CodigosErrorMicrosoft365.SinPermisosDelegados, "Microsoft no concedió los permisos necesarios.")
                    : Error.Crear("Integraciones.Microsoft365.ErrorApi", "No pudimos leer el buzón conectado."));
            }

            var perfil = await respuesta.Content.ReadFromJsonAsync<PerfilGraph>(cancellationToken);
            var buzon = perfil?.Mail ?? perfil?.UserPrincipalName;
            return string.IsNullOrWhiteSpace(buzon)
                ? Result.Fallo<string>(Error.Crear("Integraciones.Microsoft365.ErrorApi", "No pudimos leer el buzón conectado."))
                : Result.Exito(buzon);
        }
        catch (HttpRequestException ex)
        {
            logger.LogError("Fallo de red al leer el perfil de Microsoft Graph. {Diagnostico}", DiagnosticoExcepcion.Describir(ex));
            return Result.Fallo<string>(Error.Crear("Integraciones.Microsoft365.ErrorRed", "No pudimos conectar con Microsoft."));
        }
        catch (Exception ex) when (TiempoAgotadoDeProveedor.Es(ex, cancellationToken))
        {
            logger.LogError("Microsoft Graph no respondió a tiempo al leer el perfil. {Diagnostico}", DiagnosticoExcepcion.Describir(ex));
            return Result.Fallo<string>(ErrorTiempoAgotado);
        }
    }

    public async Task<Result<string>> ObtenerIdentidadBuzonAsync(string accessToken, BuzonGraph buzon, CancellationToken cancellationToken)
    {
        using var peticion = NuevaPeticionGraph(
            HttpMethod.Get, $"{RutaBuzon(buzon)}/mailFolders('Inbox')?$select=id", accessToken);
        // NuevaPeticionGraph ya pide el Id inmutable (Prefer: IdType="ImmutableId"), que no cambia aunque la
        // carpeta se mueva ni depende de la dirección por la que se abra el buzón: es lo que hace de él una
        // identidad y no solo una prueba de acceso.

        try
        {
            using var respuesta = await EnviarPeticionGraphAsync(peticion, cancellationToken);
            if (respuesta.IsSuccessStatusCode)
            {
                var carpeta = await respuesta.Content.ReadFromJsonAsync<CarpetaIdGraph>(cancellationToken);
                return string.IsNullOrWhiteSpace(carpeta?.Id) || carpeta.Id.Length > LongitudMaximaIdentidadBuzon
                    ? Result.Fallo<string>(Error.Crear("Integraciones.Microsoft365.ErrorApi", "No pudimos leer el buzón conectado."))
                    : Result.Exito(carpeta.Id);
            }

            var cuerpoError = await respuesta.Content.ReadAsStringAsync(cancellationToken);
            logger.LogWarning(
                "Microsoft Graph devolvió {StatusCode} al comprobar el acceso a un buzón (compartido: {EsCompartido}): {CodigoError}",
                (int)respuesta.StatusCode, buzon.EsCompartido, CodigoErrorGraph.Extraer(cuerpoError));

            // 403/404: el buzón está fuera del ámbito de RBAC for Applications que el administrador de
            // Exchange asignó a la aplicación en ese directorio, o la dirección no existe. Graph no
            // distingue los dos casos de forma fiable, así que el mensaje los nombra a la vez.
            // La cuenta propia de quien consiente que Exchange Online no reconoce (404 MailboxNotEnabledForRESTAPI) se distingue
            // por el código de Graph, no por su texto: el alta la explica aparte y el resto de llamadores la tratan como sin acceso.
            if (!buzon.EsCompartido && respuesta.StatusCode == System.Net.HttpStatusCode.NotFound &&
                CodigoErrorGraph.Extraer(cuerpoError) == "MailboxNotEnabledForRESTAPI")
            {
                return Result.Fallo<string>(Error.Crear(
                    CodigosErrorMicrosoft365.SinBuzonExchange, "Esta cuenta de Microsoft no tiene buzón de Exchange Online."));
            }

            return respuesta.StatusCode is System.Net.HttpStatusCode.Forbidden or System.Net.HttpStatusCode.NotFound
                ? Result.Fallo<string>(Error.Crear(
                    "Integraciones.Microsoft365.SinAccesoBuzon",
                    "No podemos abrir ese buzón: comprueba la dirección y que el administrador de Exchange haya incluido el buzón en el ámbito de la aplicación TALVEG."))
                : Result.Fallo<string>(ConEsperaPedida(
                    Error.Crear("Integraciones.Microsoft365.ErrorApi", "No pudimos leer el buzón conectado."), respuesta));
        }
        catch (HttpRequestException ex)
        {
            logger.LogError("Fallo de red al comprobar el acceso a un buzón vía Microsoft Graph. {Diagnostico}", DiagnosticoExcepcion.Describir(ex));
            return Result.Fallo<string>(Error.Crear("Integraciones.Microsoft365.ErrorRed", "No pudimos conectar con Microsoft."));
        }
        catch (Exception ex) when (TiempoAgotadoDeProveedor.Es(ex, cancellationToken))
        {
            logger.LogError("Microsoft Graph no respondió a tiempo al comprobar el acceso a un buzón. {Diagnostico}", DiagnosticoExcepcion.Describir(ex));
            return Result.Fallo<string>(ErrorTiempoAgotado);
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException or InvalidOperationException)
        {
            return Result.Fallo<string>(Error.Crear("Integraciones.Microsoft365.ErrorApi", "No pudimos leer el buzón conectado."));
        }
    }

    /// <summary>Tope de la identidad del buzón en la reclamación; un Id inmutable de carpeta ronda los 150 caracteres.</summary>
    internal const int LongitudMaximaIdentidadBuzon = CaeManager.Domain.Integraciones.ReclamacionBuzonIntegracion.LongitudMaximaIdentidadBuzon;

    /// <summary>
    /// Un tiempo agotado (ver <see cref="TiempoAgotadoDeProveedor"/>) es un fallo recuperable de Microsoft, no una
    /// cancelación, y no debe cortar la desconexión de un buzón ni la renovación del resto del Tenant. La llamada que
    /// entrega un correo no lo usa: allí el resultado es <see cref="EnvioIncierto"/>. La cancelación pedida de verdad se
    /// sigue propagando.
    /// </summary>
    private static readonly Error ErrorTiempoAgotado =
        Error.Crear(CodigosErrorMicrosoft365.TiempoAgotado, "Microsoft no respondió a tiempo.");

    /// <summary>
    /// Microsoft no rechazó la petición, solo no pudo atenderla ahora (<see cref="EsRespuestaTransitoria"/>, o un 200
    /// de tokens ilegible). Quien renueva o verifica lo reintenta en el siguiente ciclo sin pasar la conexión a ConError.
    /// </summary>
    private static readonly Error ErrorTransitorio =
        Error.Crear(CodigosErrorMicrosoft365.Transitorio, "Microsoft no ha podido atender la petición ahora; se reintentará.");

    /// <summary>
    /// Un 429 con <c>Retry-After</c> (en segundos o como fecha): el error lleva esa espera
    /// (<see cref="Error.ReintentarTras"/>) para que la verificación de la identidad no vuelva antes. Sin la cabecera, o
    /// en otro código, el error tal cual.
    /// </summary>
    internal static Error ConEsperaPedida(Error error, HttpResponseMessage respuesta)
    {
        if (respuesta.StatusCode != System.Net.HttpStatusCode.TooManyRequests || respuesta.Headers.RetryAfter is not { } reintento)
            return error;

        var espera = reintento.Delta
            ?? (reintento.Date is { } fecha ? fecha - DateTimeOffset.UtcNow : (TimeSpan?)null);
        return espera is { } valor && valor > TimeSpan.Zero ? error.ConReintentarTras(valor) : error;
    }

    /// <summary>408, 429 o 5xx: la respuesta no dice nada de la credencial ni de la suscripción.</summary>
    internal static bool EsRespuestaTransitoria(System.Net.HttpStatusCode codigo) =>
        codigo is System.Net.HttpStatusCode.RequestTimeout or System.Net.HttpStatusCode.TooManyRequests || (int)codigo >= 500;

    private sealed record CarpetaIdGraph(string? Id);

    /// <summary>
    /// Raíz de las llamadas sobre un buzón: <c>/me</c> para el propio de quien consintió (resuelto por
    /// el token, sin depender de que <c>mail</c> coincida con el UPN) y <c>/users/{dirección}</c> para
    /// uno compartido. La dirección se escapa: viene de lo que escribió quien conectó el buzón.
    /// </summary>
    internal static string RutaBuzon(BuzonGraph buzon) => RaizGraph + RecursoBuzon(buzon);

    /// <summary>La misma raíz sin el prefijo de Graph: es como la quiere el <c>resource</c> de una suscripción.</summary>
    internal static string RecursoBuzon(BuzonGraph buzon) =>
        buzon.EsCompartido ? $"users/{Uri.EscapeDataString(buzon.Direccion)}" : "me";

    public async Task<Result<string?>> EnviarRespuestaAsync(
        string accessToken, BuzonGraph buzon, string mensajeExternoIdOrigen, DestinoRespuesta destino, string cuerpoHtml,
        IReadOnlyList<AdjuntoParaEnviarDto>? adjuntos, CancellationToken cancellationToken, bool contenidoIaRevisada = false,
        Func<CancellationToken, Task<bool>>? puertaAntesDeEnviar = null)
    {
        // Graph no responde siempre a quien escribió: si el correo trae Reply-To, usa esas direcciones. Se leen antes, para
        // que salga a la dirección que decidió quien llama o no salga.
        var lectura = await LeerDireccionesDeRespuestaAsync(accessToken, buzon, mensajeExternoIdOrigen, cancellationToken);
        if (lectura.EsFallido)
            return Result.Fallo<string?>(lectura.Error);
        if (lectura.Valor.Comprobar(destino) is { } rechazo)
            return Result.Fallo<string?>(rechazo);

        var graphYaResponderiaAhi = lectura.Valor.SonSolo(destino.Direccion);
        if (contenidoIaRevisada || !graphYaResponderiaAhi)
            return await EnviarRespuestaConBorradorAsync(
                accessToken, buzon, mensajeExternoIdOrigen, destino.Direccion, graphYaResponderiaAhi ? null : lectura.Valor, cuerpoHtml,
                adjuntos, contenidoIaRevisada, puertaAntesDeEnviar, cancellationToken);

        // /reply preserva conversationId/threading automáticamente — nunca
        // reconstruir In-Reply-To/References a mano (ver
        // Project-Hydra-Negocio/tecnico/ARQUITECTURA-INTEGRACIONES.md § 12.2). Los adjuntos van dentro de
        // "message" — es la forma en que Graph permite adjuntar algo más al
        // responder, en vez de solo el comentario de texto.
        using var peticion = NuevaPeticionGraph(
            HttpMethod.Post, $"{RutaBuzon(buzon)}/messages/{Uri.EscapeDataString(mensajeExternoIdOrigen)}/reply", accessToken);
        peticion.Content = JsonContent.Create(new SolicitudRespuestaGraph(
            cuerpoHtml, ConstruirMensajeDeRespuesta(adjuntos, contenidoIaRevisada)));

        // La lectura anterior es otra llamada a Graph: mientras tanto la conexión puede haber dejado de estar operativa.
        if (puertaAntesDeEnviar is not null && !await PasaPuertaAsync(puertaAntesDeEnviar, cancellationToken))
        {
            logger.LogWarning("La conexión dejó de estar operativa antes de responder al mensaje {MensajeId}: no se envía.", mensajeExternoIdOrigen);
            return Result.Fallo<string?>(ErroresBuzonSinVerificar.Crear());
        }

        cancellationToken.ThrowIfCancellationRequested();
        // /reply responde 202 sin cuerpo: no hay Id del correo que salió.
        return await EntregarAsync(peticion, mensajeExternoIdOrigen, "No pudimos enviar la respuesta.") is { } error
            ? Result.Fallo<string?>(error)
            : Result.Exito<string?>(null);
    }

    /// <summary>Quién escribió el mensaje y a dónde pide que se le responda. Sin remitente, o si no se puede leer, falla: no se responde a ciegas.</summary>
    private async Task<Result<DireccionesDeRespuesta>> LeerDireccionesDeRespuestaAsync(
        string accessToken, BuzonGraph buzon, string mensajeId, CancellationToken cancellationToken)
    {
        var errorLectura = Error.Crear("Integraciones.Microsoft365.ErrorApi", "No pudimos comprobar a quién se responde y no ha salido nada.");
        try
        {
            using var peticion = NuevaPeticionGraph(
                HttpMethod.Get, $"{RutaBuzon(buzon)}/messages/{Uri.EscapeDataString(mensajeId)}?$select=from,replyTo", accessToken);
            using var respuesta = await EnviarPeticionGraphAsync(peticion, cancellationToken);
            if (!respuesta.IsSuccessStatusCode)
            {
                var codigoError = CodigoErrorGraph.Extraer(await respuesta.Content.ReadAsStringAsync(cancellationToken));
                logger.LogError(
                    "Microsoft Graph devolvió {StatusCode} al leer a quién se responde en el mensaje {MensajeId}: {CodigoError}",
                    (int)respuesta.StatusCode, mensajeId, codigoError);
                return Result.Fallo<DireccionesDeRespuesta>(
                    string.Equals(codigoError, CodigoGraphElementoNoEncontrado, StringComparison.Ordinal)
                        ? Error.Crear(CodigoMensajeNoEncontrado, "El mensaje al que se responde ya no está en el buzón.")
                        : errorLectura);
            }

            var mensaje = await respuesta.Content.ReadFromJsonAsync<DireccionesDeMensajeGraph>(cancellationToken);
            if (mensaje?.From?.EmailAddress?.Address is not { } remitente || string.IsNullOrWhiteSpace(remitente))
            {
                logger.LogError("Microsoft Graph devolvió el mensaje {MensajeId} sin remitente: no se responde.", mensajeId);
                return Result.Fallo<DireccionesDeRespuesta>(errorLectura);
            }

            return Result.Exito(new DireccionesDeRespuesta(remitente, Direcciones(mensaje.ReplyTo)));
        }
        catch (HttpRequestException ex)
        {
            logger.LogError("Fallo de red al leer a quién se responde en el mensaje {MensajeId}. {Diagnostico}", mensajeId, DiagnosticoExcepcion.Describir(ex));
            return Result.Fallo<DireccionesDeRespuesta>(Error.Crear(CodigosErrorMicrosoft365.ErrorRed, "No pudimos conectar con Microsoft."));
        }
        catch (Exception ex) when (TiempoAgotadoDeProveedor.Es(ex, cancellationToken))
        {
            logger.LogError("Microsoft Graph no respondió a tiempo al leer a quién se responde en el mensaje {MensajeId}. {Diagnostico}",
                mensajeId, DiagnosticoExcepcion.Describir(ex));
            return Result.Fallo<DireccionesDeRespuesta>(ErrorTiempoAgotado);
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException or InvalidOperationException)
        {
            logger.LogError("Microsoft Graph devolvió una respuesta ilegible al leer a quién se responde en el mensaje {MensajeId}. {Diagnostico}",
                mensajeId, DiagnosticoExcepcion.Describir(ex));
            return Result.Fallo<DireccionesDeRespuesta>(errorLectura);
        }
    }

    /// <summary>Una por entrada: la que llega sin dirección se conserva como <see cref="DireccionesDeRespuesta.SinLeer"/>, no se descarta.</summary>
    private static List<string> Direcciones(IReadOnlyList<EmailAddressGraph>? destinatarios) =>
        (destinatarios ?? []).Select(d => d?.EmailAddress?.Address is { } a && !string.IsNullOrWhiteSpace(a) ? a : DireccionesDeRespuesta.SinLeer).ToList();

    /// <summary>
    /// La única llamada que entrega el correo (/reply o /send); null si Graph lo aceptó. No atiende a la cancelación de
    /// quien llama: cortada a medias no se sabría si salió, y la acota el plazo HTTP. Quien llama la comprueba justo
    /// antes. Devuelve <see cref="EnvioIncierto.Correo"/> cuando Graph pudo aceptarlo sin confirmarlo; cualquier otro
    /// error consta como no enviado.
    /// </summary>
    private async Task<Error?> EntregarAsync(HttpRequestMessage peticion, string mensajeId, string mensajeDeRechazo)
    {
        try
        {
            using var respuesta = await EnviarPeticionGraphAsync(peticion, CancellationToken.None, leerCuerpoDeExito: false);
            if (respuesta.IsSuccessStatusCode)
                return null;

            var cuerpoError = await respuesta.Content.ReadAsStringAsync(CancellationToken.None);
            logger.LogError(
                "Microsoft Graph devolvió {StatusCode} al enviar el correo {MensajeId}: {CodigoError}",
                (int)respuesta.StatusCode, mensajeId, CodigoErrorGraph.Extraer(cuerpoError));
            return ReintentoSinRepetirEnvios.EsRespuestaIncierta(respuesta.StatusCode)
                ? EnvioIncierto.Correo
                : Error.Crear("Integraciones.Microsoft365.ErrorEnvio", mensajeDeRechazo);
        }
        catch (HttpRequestException ex)
        {
            logger.LogError("Fallo de red al enviar el correo {MensajeId} vía Microsoft Graph. {Diagnostico}",
                mensajeId, DiagnosticoExcepcion.Describir(ex));
            return ReintentoSinRepetirEnvios.FalloAntesDeEnviar(ex)
                ? Error.Crear(CodigosErrorMicrosoft365.ErrorRed, "No pudimos conectar con Microsoft.")
                : EnvioIncierto.Correo;
        }
        // Aquí no se atiende a ningún token: cualquier cancelación viene del transporte, y el mensaje pudo salir.
        catch (Exception ex) when (ex is OperationCanceledException or TimeoutRejectedException)
        {
            logger.LogError("Microsoft Graph no respondió a tiempo al enviar el correo {MensajeId}: no se sabe si salió. {Diagnostico}",
                mensajeId, DiagnosticoExcepcion.Describir(ex));
            return EnvioIncierto.Correo;
        }
    }

    /// <summary>
    /// Respuesta que hay que comprobar antes de que salga: la que lleva la marca de contenido de Vega revisado (issue #2007,
    /// D-5) y la que va a una dirección distinta de la que usaría Graph. No se usa /reply porque, si Graph ignorara en
    /// silencio las cabeceras o el destinatario de su «message», saldría sin marca o a otra dirección y el registro diría lo
    /// contrario. Se crea el borrador (createReply, que conserva el hilo igual que /reply), se le fija el destinatario si
    /// hace falta, se lee y solo se envía si está como tiene que estar. Si no, o si no se puede leer, falla cerrado: se
    /// borra el borrador y no sale nada.
    /// </summary>
    /// <param name="pedidas">Las direcciones del correo si hay que fijar el destinatario; <c>null</c> si Graph ya respondería a él.</param>
    private async Task<Result<string?>> EnviarRespuestaConBorradorAsync(
        string accessToken, BuzonGraph buzon, string mensajeExternoIdOrigen, string destinatario, DireccionesDeRespuesta? pedidas, string cuerpoHtml,
        IReadOnlyList<AdjuntoParaEnviarDto>? adjuntos, bool contenidoIaRevisada, Func<CancellationToken, Task<bool>>? puertaAntesDeEnviar,
        CancellationToken cancellationToken)
    {
        var errorEnvio = Error.Crear("Integraciones.Microsoft365.ErrorEnvio", "No pudimos enviar la respuesta.");
        try
        {
            using var peticionBorrador = NuevaPeticionGraph(
                HttpMethod.Post, $"{RutaBuzon(buzon)}/messages/{Uri.EscapeDataString(mensajeExternoIdOrigen)}/createReply", accessToken);
            peticionBorrador.Headers.TryAddWithoutValidation("Prefer", "IdType=\"ImmutableId\"");
            peticionBorrador.Content = JsonContent.Create(new SolicitudRespuestaGraph(
                cuerpoHtml, ConstruirMensajeDeRespuesta(adjuntos, contenidoIaRevisada)));

            using var respuestaBorrador = await EnviarPeticionGraphAsync(peticionBorrador, cancellationToken);
            if (!respuestaBorrador.IsSuccessStatusCode)
            {
                var cuerpoError = await respuestaBorrador.Content.ReadAsStringAsync(cancellationToken);
                logger.LogError(
                    "Microsoft Graph devolvió {StatusCode} al crear la respuesta al mensaje {MensajeId}: {CodigoError}",
                    (int)respuestaBorrador.StatusCode, mensajeExternoIdOrigen, CodigoErrorGraph.Extraer(cuerpoError));
                return Result.Fallo<string?>(
                    respuestaBorrador.StatusCode == System.Net.HttpStatusCode.Forbidden
                        ? SinPermisoDeBorrador(buzon, pedidas, contenidoIaRevisada)
                        : errorEnvio);
            }

            var borrador = await respuestaBorrador.Content.ReadFromJsonAsync<RespuestaCrearMensajeGraph>(cancellationToken);
            if (string.IsNullOrWhiteSpace(borrador?.Id))
            {
                logger.LogError("Microsoft Graph no devolvió un Id al crear la respuesta al mensaje {MensajeId}.", mensajeExternoIdOrigen);
                return Result.Fallo<string?>(errorEnvio);
            }

            var borradorId = borrador.Id!;

            // Desde aquí hay un borrador en el buzón. Si la lectura dice que no está como debe, si no pasa la puerta,
            // si consta que /send no lo envió o si se cancela antes de /send, se borra con un token propio, para que no quede
            // en Borradores listo para enviarse desde Outlook sin marca o a otra dirección. La cancelación sigue subiendo (revisiones Codex r3 y
            // r4 de la #2007). Fuera de esa garantía: una excepción no prevista (ni de red, ni de JSON, ni cancelación) y un
            // /send de resultado incierto (EnvioIncierto), en el que el correo pudo salir y el borrador no se toca.
            try
            {
                var antes = pedidas is null ? null : await LeerBorradorAsync(accessToken, buzon, borradorId, cancellationToken);
                if ((pedidas is not null && !await FijarDestinatarioAsync(accessToken, buzon, borradorId, destinatario, cancellationToken))
                    || await LeerBorradorAsync(accessToken, buzon, borradorId, cancellationToken) is not { } borradorLeido
                    || !VaSoloA(borradorLeido, destinatario, pedidas, antes)
                    || (contenidoIaRevisada && !LlevaLaMarca(borradorLeido)))
                {
                    logger.LogError(
                        "No consta que el borrador de respuesta {MensajeId} vaya solo a la dirección elegida o lleve la cabecera {Cabecera}: no se envía.",
                        borradorId, OrigenContenidoEnvio.NombreCabecera);
                    await EliminarBorradorAsync(accessToken, buzon, borradorId, CancellationToken.None);
                    return Result.Fallo<string?>(errorEnvio);
                }

                // Son varias llamadas a Graph: la conexión puede dejar de estar operativa entre crear el borrador y enviarlo.
                if (puertaAntesDeEnviar is not null && !await PasaPuertaAsync(puertaAntesDeEnviar, cancellationToken))
                {
                    logger.LogWarning(
                        "La conexión dejó de estar operativa entre crear la respuesta {MensajeId} y enviarla: no se envía.", borradorId);
                    await EliminarBorradorAsync(accessToken, buzon, borradorId, CancellationToken.None);
                    return Result.Fallo<string?>(ErroresBuzonSinVerificar.Crear());
                }

                cancellationToken.ThrowIfCancellationRequested();
            }
            catch (OperationCanceledException)
            {
                await EliminarBorradorAsync(accessToken, buzon, borradorId, CancellationToken.None);
                throw;
            }

            using var peticionEnvio = NuevaPeticionGraph(
                HttpMethod.Post, $"{RutaBuzon(buzon)}/messages/{Uri.EscapeDataString(borradorId)}/send", accessToken);
            peticionEnvio.Headers.TryAddWithoutValidation("Prefer", "IdType=\"ImmutableId\"");
            // El Id inmutable sobrevive al paso de Borradores a Elementos enviados: identifica el correo que salió.
            if (await EntregarAsync(peticionEnvio, borradorId, errorEnvio.Mensaje) is not { } errorDeEntrega)
                return Result.Exito<string?>(borradorId);

            if (!EnvioIncierto.Es(errorDeEntrega))
                await EliminarBorradorAsync(accessToken, buzon, borradorId, CancellationToken.None);
            return Result.Fallo<string?>(errorDeEntrega);
        }
        catch (HttpRequestException ex)
        {
            logger.LogError("Fallo de red al responder al mensaje {MensajeId} vía Microsoft Graph. {Diagnostico}",
                mensajeExternoIdOrigen, DiagnosticoExcepcion.Describir(ex));
            return Result.Fallo<string?>(Error.Crear("Integraciones.Microsoft365.ErrorRed", "No pudimos conectar con Microsoft."));
        }
        // Aquí llega el tiempo agotado de createReply: el borrador pudo quedar creado, sin id con que borrarlo, y no salió
        // nada. El de /send lo resuelve EntregarAsync.
        catch (Exception ex) when (TiempoAgotadoDeProveedor.Es(ex, cancellationToken))
        {
            logger.LogError("Microsoft Graph no respondió a tiempo al responder al mensaje {MensajeId} con borrador. {Diagnostico}",
                mensajeExternoIdOrigen, DiagnosticoExcepcion.Describir(ex));
            return Result.Fallo<string?>(ErrorTiempoAgotado);
        }
    }

    /// <summary>
    /// Deja <paramref name="destinatario"/> como único destinatario del borrador. Un fallo se devuelve, sin lanzar, para que
    /// quien llama borre el borrador.
    /// </summary>
    private async Task<bool> FijarDestinatarioAsync(
        string accessToken, BuzonGraph buzon, string borradorId, string destinatario, CancellationToken cancellationToken)
    {
        try
        {
            using var peticion = NuevaPeticionGraph(
                HttpMethod.Patch, $"{RutaBuzon(buzon)}/messages/{Uri.EscapeDataString(borradorId)}", accessToken);
            peticion.Content = JsonContent.Create(new DestinatariosDeMensajeGraph([new EmailAddressGraph(new DireccionGraph(destinatario))], [], []));
            using var respuesta = await EnviarPeticionGraphAsync(peticion, cancellationToken, leerCuerpoDeExito: false);
            if (respuesta.IsSuccessStatusCode)
                return true;

            logger.LogError("Microsoft Graph devolvió {StatusCode} al fijar el destinatario del borrador {MensajeId}.",
                (int)respuesta.StatusCode, borradorId);
            return false;
        }
        catch (Exception ex) when (ex is HttpRequestException || TiempoAgotadoDeProveedor.Es(ex, cancellationToken))
        {
            logger.LogWarning("No se pudo fijar el destinatario del borrador {MensajeId}. {Diagnostico}", borradorId, DiagnosticoExcepcion.Describir(ex));
            return false;
        }
    }

    /// <summary>
    /// Por qué no se ha podido crear el borrador: responder por /reply solo pide Mail.Send, que es lo que tienen los buzones conectados;
    /// crear un borrador pide Mail.ReadWrite. Se nombra, para que no parezca un fallo de Microsoft, y se dice qué se puede hacer: a la única
    /// dirección que pide el correo sí se responde sin ese permiso.
    /// </summary>
    private static Error SinPermisoDeBorrador(BuzonGraph buzon, DireccionesDeRespuesta? pedidas, bool contenidoIaRevisada)
    {
        var quienLoConcede = buzon.EsCompartido
            ? " El administrador de Exchange puede concedérselo a la aplicación."
            : string.Empty;
        return Error.Crear(CodigosErrorMicrosoft365.SinPermisoEscritura, (contenidoIaRevisada, pedidas) switch
        {
            (true, _) =>
                "Este buzón no permite enviar respuestas redactadas por Vega desde TALVEG: falta el permiso de escritura (Mail.ReadWrite). No ha salido nada." + quienLoConcede,
            (false, { Otras: [var unica] }) when pedidas.SonSolo(unica) =>
                $"Este buzón no permite a TALVEG cambiar a quién se responde: falta el permiso de escritura (Mail.ReadWrite). No ha salido nada. Puedes responder a {unica}, que es la dirección que pide el correo, o hacerlo desde Outlook." + quienLoConcede,
            _ =>
                "Este buzón no permite a TALVEG cambiar a quién se responde: falta el permiso de escritura (Mail.ReadWrite). No ha salido nada. Responde a este correo desde Outlook." + quienLoConcede,
        });
    }

    /// <summary>
    /// El borrador va a una sola dirección, sin copias, y es la de <paramref name="destinatario"/>. Exchange puede devolver la dirección
    /// principal de un buzón de la organización cuando se le dio un alias, así que una distinta no basta para rechazarlo:
    /// si no hubo que fijar nada, es a quien Graph responde; si se fijó, tiene que haber cambiado respecto a
    /// <paramref name="antes"/> (no se ignoró el cambio) y no ser otra de las que pide el correo. Sin esa lectura previa, solo vale la literal.
    /// </summary>
    private static bool VaSoloA(
        BorradorDeRespuestaGraph borrador, string destinatario, DireccionesDeRespuesta? pedidas, BorradorDeRespuestaGraph? antes)
    {
        if (borrador.CcRecipients is { Count: > 0 } || borrador.BccRecipients is { Count: > 0 }
            || borrador.ToRecipients is not [{ EmailAddress.Address: { } unico }] || string.IsNullOrWhiteSpace(unico))
            return false;
        if (pedidas is null || DireccionesDeRespuesta.Misma(unico, destinatario))
            return true;

        var previas = Direcciones(antes?.ToRecipients);
        return previas.Count > 0
            && !(previas is [var previa] && DireccionesDeRespuesta.Misma(previa, unico))
            && !pedidas.ResponderA.Any(d => DireccionesDeRespuesta.Misma(d, unico));
    }

    private static bool LlevaLaMarca(BorradorDeRespuestaGraph borrador) =>
        borrador.InternetMessageHeaders?.Any(c =>
            string.Equals(c.Name, OrigenContenidoEnvio.NombreCabecera, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(c.Value?.Trim(), OrigenContenidoEnvio.ValorCabeceraIaRevisada, StringComparison.Ordinal)) == true;

    /// <summary>
    /// A quién va el borrador y con qué cabeceras. Cualquier fallo de lectura (también uno de red o una respuesta ilegible) da
    /// <c>null</c>, sin lanzar, para que quien llama borre el borrador en vez de dejarlo huérfano en Borradores.
    /// </summary>
    private async Task<BorradorDeRespuestaGraph?> LeerBorradorAsync(
        string accessToken, BuzonGraph buzon, string borradorId, CancellationToken cancellationToken)
    {
        try
        {
            using var peticion = NuevaPeticionGraph(
                HttpMethod.Get, $"{RutaBuzon(buzon)}/messages/{Uri.EscapeDataString(borradorId)}?$select=toRecipients,ccRecipients,bccRecipients,internetMessageHeaders", accessToken);
            peticion.Headers.TryAddWithoutValidation("Prefer", "IdType=\"ImmutableId\"");
            using var respuesta = await EnviarPeticionGraphAsync(peticion, cancellationToken);
            return respuesta.IsSuccessStatusCode
                ? await respuesta.Content.ReadFromJsonAsync<BorradorDeRespuestaGraph>(cancellationToken)
                : null;
        }
        // Un tiempo agotado también es un fallo de lectura. Una cancelación pedida sí sube.
        catch (Exception ex) when (ex is HttpRequestException or System.Text.Json.JsonException ||
                                   TiempoAgotadoDeProveedor.Es(ex, cancellationToken))
        {
            logger.LogWarning("No se pudo leer el borrador de respuesta {MensajeId}. {Diagnostico}",
                borradorId, DiagnosticoExcepcion.Describir(ex));
            return null;
        }
    }

    public async Task<Result<MensajeEnviadoGraphDto>> EnviarNuevoMensajeAsync(
        string accessToken, BuzonGraph buzon, IReadOnlyList<string> destinatarios, string asunto, string cuerpoHtml,
        IReadOnlyList<AdjuntoParaEnviarDto>? adjuntos, Func<CancellationToken, Task<bool>> puertaAntesDeEnviar,
        CancellationToken cancellationToken, IReadOnlyList<string>? copia = null, bool contenidoIaRevisada = false)
    {
        // En un buzón compartido el borrador se crea en SUS Borradores: Exchange lo envía entonces
        // como el compartido (Send As) o en su nombre (Send on Behalf), según el permiso que tenga
        // quien consintió, sin necesidad de fijar "from" a mano.
        using var peticionBorrador = NuevaPeticionGraph(HttpMethod.Post, $"{RutaBuzon(buzon)}/messages", accessToken);

        // Los Ids de mensaje de Graph NO son estables: al enviar el borrador,
        // el mensaje se mueve de Borradores a Elementos enviados y cambia de
        // Id, así que el que devuelve la creación dejaría de resolver. Esta
        // preferencia pide el Id inmutable, que sobrevive al movimiento. Si el
        // inquilino no la tiene habilitada, Graph la ignora en silencio y
        // devuelve el Id normal — se degrada al comportamiento anterior, no
        // falla. Pendiente de comprobar contra un buzón real (misma laguna que
        // el resto de la integración, Project-Hydra-Negocio/tecnico/docs/COMUNICACIONES.md § 9).
        peticionBorrador.Headers.TryAddWithoutValidation("Prefer", "IdType=\"ImmutableId\"");

        peticionBorrador.Content = JsonContent.Create(
            new MensajeNuevoGraph(
                asunto,
                new CuerpoMensajeGraphConTipo("HTML", cuerpoHtml),
                destinatarios.Select(d => new EmailAddressGraph(new DireccionGraph(d))).ToList(),
                ConstruirAdjuntosGraph(adjuntos),
                copia is { Count: > 0 } ? copia.Select(d => new EmailAddressGraph(new DireccionGraph(d))).ToList() : null,
                CabecerasDeOrigen(contenidoIaRevisada)));

        try
        {
            using var respuestaBorrador = await EnviarPeticionGraphAsync(peticionBorrador, cancellationToken);
            if (!respuestaBorrador.IsSuccessStatusCode)
            {
                var cuerpoError = await respuestaBorrador.Content.ReadAsStringAsync(cancellationToken);
                logger.LogError(
                    "Microsoft Graph devolvió {StatusCode} al crear un borrador: {CodigoError}",
                    (int)respuestaBorrador.StatusCode, CodigoErrorGraph.Extraer(cuerpoError));
                // Un compartido con solo «Application Mail.Read» y «Application Mail.Send» en Exchange lee
                // y responde, pero no puede crear el borrador de un mensaje nuevo: le falta
                // «Application Mail.ReadWrite». Se nombra para que no parezca un fallo de Microsoft.
                return Result.Fallo<MensajeEnviadoGraphDto>(
                    buzon.EsCompartido && respuestaBorrador.StatusCode == System.Net.HttpStatusCode.Forbidden
                        ? Error.Crear(CodigosErrorMicrosoft365.SinPermisoEscritura,
                            "Este buzón compartido no permite enviar mensajes nuevos desde TALVEG: el administrador de Exchange debe concederle a la aplicación permiso de escritura (Mail.ReadWrite).")
                        : Error.Crear("Integraciones.Microsoft365.ErrorEnvio", "No pudimos enviar el mensaje."));
            }

            var borrador = await respuestaBorrador.Content.ReadFromJsonAsync<RespuestaCrearMensajeGraph>(cancellationToken);
            if (string.IsNullOrWhiteSpace(borrador?.Id) || string.IsNullOrWhiteSpace(borrador.ConversationId))
            {
                logger.LogError("Microsoft Graph no devolvió un Id o ConversationId válido al crear un borrador.");
                return Result.Fallo<MensajeEnviadoGraphDto>(Error.Crear("Integraciones.Microsoft365.ErrorEnvio", "No pudimos enviar el mensaje."));
            }

            var mensajeExternoId = borrador.Id!;
            var hiloExternoId = borrador.ConversationId!;

            // Puerta entre crear y enviar: crear el borrador es una llamada a Graph, y mientras tanto la conexión puede
            // haber pasado a ConError o haberse desconectado. Si ya no está operativa (o no se puede comprobar), el
            // borrador no sale: se borra y el envío falla como cualquier otro envío desde un buzón sin verificar.
            bool operativa;
            try
            {
                operativa = await PasaPuertaAsync(puertaAntesDeEnviar, cancellationToken);
                cancellationToken.ThrowIfCancellationRequested();
            }
            catch (OperationCanceledException)
            {
                await EliminarBorradorAsync(accessToken, buzon, mensajeExternoId, CancellationToken.None);
                throw;
            }

            if (!operativa)
            {
                logger.LogWarning(
                    "La conexión dejó de estar operativa entre crear el borrador {MensajeId} y enviarlo: no se envía.", mensajeExternoId);
                await EliminarBorradorAsync(accessToken, buzon, mensajeExternoId, CancellationToken.None);
                // El borrado no se corta a medias, pero una cancelación pedida mientras tanto sube a quien llama.
                cancellationToken.ThrowIfCancellationRequested();
                return Result.Fallo<MensajeEnviadoGraphDto>(ErroresBuzonSinVerificar.Crear());
            }

            using var peticionEnvio = NuevaPeticionGraph(
                HttpMethod.Post, $"{RutaBuzon(buzon)}/messages/{Uri.EscapeDataString(mensajeExternoId)}/send", accessToken);
            // La preferencia va también aquí: Graph solo interpreta un Id
            // inmutable en la URL si la petición la declara. Sin esto, un Id
            // inmutable se leería como Id normal y la llamada fallaría.
            peticionEnvio.Headers.TryAddWithoutValidation("Prefer", "IdType=\"ImmutableId\"");

            if (await EntregarAsync(peticionEnvio, mensajeExternoId, "No pudimos enviar el mensaje.") is { } errorDeEntrega)
            {
                // Con un resultado incierto el correo pudo salir: el borrador no se toca.
                if (!EnvioIncierto.Es(errorDeEntrega))
                    await EliminarBorradorAsync(accessToken, buzon, mensajeExternoId, CancellationToken.None);
                return Result.Fallo<MensajeEnviadoGraphDto>(errorDeEntrega);
            }

            return Result.Exito(new MensajeEnviadoGraphDto(mensajeExternoId, hiloExternoId));
        }
        catch (HttpRequestException ex)
        {
            logger.LogError("Fallo de red al enviar un mensaje nuevo vía Microsoft Graph. {Diagnostico}", DiagnosticoExcepcion.Describir(ex));
            return Result.Fallo<MensajeEnviadoGraphDto>(Error.Crear("Integraciones.Microsoft365.ErrorRed", "No pudimos conectar con Microsoft."));
        }
        // Al crear el borrador: pudo quedar creado, sin id con que borrarlo, y no salió nada. El de /send, en EntregarAsync.
        catch (Exception ex) when (TiempoAgotadoDeProveedor.Es(ex, cancellationToken))
        {
            logger.LogError("Microsoft Graph no respondió a tiempo al enviar un mensaje nuevo. {Diagnostico}", DiagnosticoExcepcion.Describir(ex));
            return Result.Fallo<MensajeEnviadoGraphDto>(ErrorTiempoAgotado);
        }
    }

    /// <summary>
    /// Falla cerrado: una puerta que lanza (la base no responde) cuenta como no superada. La cancelación de la propia
    /// operación sí se propaga.
    /// </summary>
    private async Task<bool> PasaPuertaAsync(
        Func<CancellationToken, Task<bool>> puerta, CancellationToken cancellationToken)
    {
        try
        {
            return await puerta(cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            logger.LogError("No se pudo comprobar la conexión antes de la siguiente llamada a Graph: no se hace. {Diagnostico}",
                DiagnosticoExcepcion.Describir(ex));
            return false;
        }
    }

    /// <summary>
    /// Mejor esfuerzo: un borrador que no se envió no debe quedarse en Borradores del buzón. Si el borrado falla, el
    /// borrador se queda allí sin enviar; no hay reintento. La cancelación pedida no es un fallo del borrado: se propaga.
    /// </summary>
    private async Task EliminarBorradorAsync(string accessToken, BuzonGraph buzon, string mensajeExternoId, CancellationToken cancellationToken)
    {
        try
        {
            using var peticionEliminar = NuevaPeticionGraph(
                HttpMethod.Delete, $"{RutaBuzon(buzon)}/messages/{Uri.EscapeDataString(mensajeExternoId)}", accessToken);
            peticionEliminar.Headers.TryAddWithoutValidation("Prefer", "IdType=\"ImmutableId\"");
            using var respuesta = await EnviarPeticionGraphAsync(peticionEliminar, cancellationToken, leerCuerpoDeExito: false);
            if (!respuesta.IsSuccessStatusCode)
                logger.LogWarning(
                    "Microsoft Graph devolvió {StatusCode} al eliminar el borrador sin enviar {MensajeId}.", (int)respuesta.StatusCode, mensajeExternoId);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning("No se pudo eliminar el borrador huérfano {MensajeId}. {Diagnostico}",
                mensajeExternoId, DiagnosticoExcepcion.Describir(ex));
        }
    }

    /// <summary>
    /// El «message» de /reply o de createReply: solo si hay adjuntos o la marca de origen, porque sin él Graph responde con
    /// el comentario tal cual. La marca solo va por createReply (<see cref="EnviarRespuestaConBorradorAsync"/>), que comprueba
    /// en el borrador que Graph la guardó.
    /// </summary>
    private static MensajeConAdjuntosGraph? ConstruirMensajeDeRespuesta(
        IReadOnlyList<AdjuntoParaEnviarDto>? adjuntos, bool contenidoIaRevisada)
    {
        var cabeceras = CabecerasDeOrigen(contenidoIaRevisada);
        return adjuntos is { Count: > 0 } || cabeceras is not null
            ? new MensajeConAdjuntosGraph(ConstruirAdjuntosGraph(adjuntos), cabeceras)
            : null;
    }

    /// <summary>
    /// <c>internetMessageHeaders</c> con la marca de contenido redactado por Vega y revisado por una persona (issue #2007,
    /// D-5); null sin ella, para no mandar la propiedad. Ninguna otra cabecera propia sale de aquí.
    /// </summary>
    private static IReadOnlyList<CabeceraGraph>? CabecerasDeOrigen(bool contenidoIaRevisada) =>
        contenidoIaRevisada
            ? [new CabeceraGraph(OrigenContenidoEnvio.NombreCabecera, OrigenContenidoEnvio.ValorCabeceraIaRevisada)]
            : null;

    private static IReadOnlyList<AdjuntoEnvioGraph>? ConstruirAdjuntosGraph(IReadOnlyList<AdjuntoParaEnviarDto>? adjuntos) =>
        adjuntos is { Count: > 0 }
            ? adjuntos.Select(a => new AdjuntoEnvioGraph(a.NombreArchivo, a.TipoContenido, Convert.ToBase64String(a.Contenido))).ToList()
            : null;

    public async Task<Result<MensajeGraphDto>> ObtenerMensajeAsync(
        string accessToken, BuzonGraph buzon, string mensajeId, CancellationToken cancellationToken)
    {
        // $expand=attachments trae los metadatos de los adjuntos en el mismo
        // viaje — el contenido en sí (contentBytes) no, por eso
        // ObtenerContenidoAdjuntoAsync es una llamada aparte: descargar el
        // contenido de todos los adjuntos de un mensaje que quizás nadie
        // vaya a abrir sería desperdiciar ancho de banda en el caso común.
        var urlMensaje = $"{RutaBuzon(buzon)}/messages/{Uri.EscapeDataString(mensajeId)}";
        var urlSinAdjuntos = urlMensaje +
            "?$select=subject,from,replyTo,toRecipients,ccRecipients,body,receivedDateTime,conversationId,hasAttachments,internetMessageHeaders" +
            "&$expand=attachments($select=";

        try
        {
            using var respuesta = await EnviarLecturaMensajeAsync(accessToken, urlSinAdjuntos, mensajeId, cancellationToken);
            if (!respuesta.IsSuccessStatusCode)
            {
                // Un 403, un 429 o un 5xx no dicen nada del mensaje, y tratarlos como borrado perdería la
                // notificación: la ingesta los reintenta. Un 404 tampoco basta: /users/{buzón}/messages/{id} da 404
                // también si el buzón ya no existe. Solo ErrorItemNotFound dice que falta el mensaje (borrado entre la
                // notificación y la lectura); cualquier otro código de 404, o uno ilegible, puede ser del buzón y
                // deja el evento sin resolver.
                if (respuesta.StatusCode != System.Net.HttpStatusCode.NotFound)
                    return Result.Fallo<MensajeGraphDto>(Error.Crear("Integraciones.Microsoft365.ErrorApi", "No pudimos leer el mensaje."));

                var codigoError = CodigoErrorGraph.Extraer(await respuesta.Content.ReadAsStringAsync(cancellationToken));
                if (string.Equals(codigoError, CodigoGraphElementoNoEncontrado, StringComparison.Ordinal))
                    return Result.Fallo<MensajeGraphDto>(Error.Crear(CodigoMensajeNoEncontrado, "El mensaje ya no está en el buzón."));

                logger.LogWarning(
                    "Microsoft Graph devolvió 404 ({CodigoError}) al leer el mensaje {MensajeId}: puede faltar el buzón, no se da por borrado.",
                    codigoError, mensajeId);
                return Result.Fallo<MensajeGraphDto>(Error.Crear(
                    CodigosErrorMicrosoft365.BuzonNoEncontrado, "Microsoft 365 no encuentra el buzón de este mensaje."));
            }

            // Un 200 cuyo JSON no es un objeto (`null`, una lista, un número) es JSON válido sin ninguno de los campos
            // obligatorios: mensaje incompleto, como el que no trae remitente. Espera sin gastar intento (Retenido a las
            // 72 h) en vez de agotar intentos hasta DescartadoDefinitivo. Solo un cuerpo que ni siquiera es JSON sigue
            // siendo ilegible (ErrorApi, abajo).
            using var documento = await JsonDocument.ParseAsync(
                await respuesta.Content.ReadAsStreamAsync(cancellationToken), cancellationToken: cancellationToken);
            var mensaje = documento.RootElement.ValueKind == JsonValueKind.Object
                ? documento.RootElement.Deserialize<MensajeDetalleGraph>(OpcionesJsonWeb)
                : null;
            if (mensaje is null)
            {
                logger.LogWarning(
                    "Microsoft Graph devolvió el mensaje {MensajeId} como JSON {Tipo}, no como objeto: se reintentará sin darlo por procesado.",
                    mensajeId, documento.RootElement.ValueKind);
                return Result.Fallo<MensajeGraphDto>(Error.Crear(
                    CodigosErrorMicrosoft365.MensajeIncompleto, "Microsoft 365 devolvió el mensaje incompleto."));
            }

            // Campos obligatorios (CodigosErrorMicrosoft365.MensajeIncompleto): sin ellos no se inventa remitente, fecha
            // ni hilo; el evento espera sin gastar intento y sin marcarse procesado.
            if (documento.RootElement.TryGetProperty("attachments@odata.nextLink", out var continuacion)
                && continuacion.ValueKind != JsonValueKind.Null)
            {
                mensaje = mensaje with
                {
                    Attachments = await CompletarAdjuntosAsync(accessToken, urlMensaje, mensaje.Attachments, continuacion, cancellationToken)
                };
            }
            if (CampoObligatorioAusente(mensaje) is { } campoAusente)
            {
                logger.LogWarning(
                    "Microsoft Graph devolvió el mensaje {MensajeId} sin {Campo}: se reintentará sin darlo por procesado.",
                    mensajeId, campoAusente);
                return Result.Fallo<MensajeGraphDto>(Error.Crear(
                    CodigosErrorMicrosoft365.MensajeIncompleto, "Microsoft 365 devolvió el mensaje incompleto."));
            }

            var participantes = new List<ParticipanteGraphDto>();
            if (!string.IsNullOrWhiteSpace(mensaje.From?.EmailAddress?.Address))
                participantes.Add(new ParticipanteGraphDto(mensaje.From.EmailAddress.Address, RolParticipante.De));
            // Cada elemento de las listas puede venir null (`"toRecipients":[null]` es JSON válido): se salta, no rompe el lote.
            participantes.AddRange((mensaje.ToRecipients ?? [])
                .Where(r => !string.IsNullOrWhiteSpace(r?.EmailAddress?.Address))
                .Select(r => new ParticipanteGraphDto(r!.EmailAddress!.Address!, RolParticipante.Para)));
            participantes.AddRange((mensaje.CcRecipients ?? [])
                .Where(r => !string.IsNullOrWhiteSpace(r?.EmailAddress?.Address))
                .Select(r => new ParticipanteGraphDto(r!.EmailAddress!.Address!, RolParticipante.Cc)));

            var asunto = string.IsNullOrWhiteSpace(mensaje.Subject) ? "(sin asunto)" : mensaje.Subject;

            var adjuntos = (mensaje.Attachments ?? [])
                .Where(a => !string.IsNullOrWhiteSpace(a?.Id))
                .DistinctBy(a => a.Id, StringComparer.Ordinal)
                .Select(a => new AdjuntoGraphDto(a!.Id!, string.IsNullOrWhiteSpace(a.Name) ? NombreAdjuntoSinNombre : a.Name, a.ContentType ?? "application/octet-stream", a.Size ?? 0, a.IsInline ?? false, a.ContentId))
                .ToList();

            return Result.Exito(new MensajeGraphDto(
                MensajeExternoId: mensajeId,
                HiloExternoId: mensaje.ConversationId ?? mensajeId,
                Asunto: asunto,
                Remitente: mensaje.From?.EmailAddress?.Address ?? "desconocido@microsoft365.local",
                CuerpoHtml: mensaje.Body?.Content ?? string.Empty,
                FechaUtc: mensaje.ReceivedDateTime ?? DateTime.UtcNow,
                Participantes: participantes,
                Adjuntos: adjuntos,
                Cabeceras: mensaje.InternetMessageHeaders?.Where(c => c is not null)
                    .Select(c => new CabeceraCorreoDto(c!.Name ?? string.Empty, c.Value ?? string.Empty)).ToList(),
                ResponderA: Direcciones(mensaje.ReplyTo)));
        }
        catch (HttpRequestException ex)
        {
            logger.LogError("Fallo de red al leer el mensaje {MensajeId} vía Microsoft Graph. {Diagnostico}", mensajeId, DiagnosticoExcepcion.Describir(ex));
            return Result.Fallo<MensajeGraphDto>(Error.Crear("Integraciones.Microsoft365.ErrorRed", "No pudimos conectar con Microsoft."));
        }
        catch (Exception ex) when (TiempoAgotadoDeProveedor.Es(ex, cancellationToken))
        {
            logger.LogError("Microsoft Graph no respondió a tiempo al leer el mensaje {MensajeId}. {Diagnostico}", mensajeId, DiagnosticoExcepcion.Describir(ex));
            return Result.Fallo<MensajeGraphDto>(ErrorTiempoAgotado);
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException or InvalidOperationException)
        {
            // Un 200 con un cuerpo ilegible es un fallo de Graph como otro cualquiera: se devuelve, para que la ingesta
            // siga con los demás mensajes del lote y reintente este.
            logger.LogError("Microsoft Graph devolvió un mensaje {MensajeId} ilegible. {Diagnostico}", mensajeId, DiagnosticoExcepcion.Describir(ex));
            return Result.Fallo<MensajeGraphDto>(Error.Crear("Integraciones.Microsoft365.ErrorApi", "No pudimos leer el mensaje."));
        }
    }

    /// <summary>
    /// Campos que se piden de cada adjunto, del más completo al mínimo. <c>contentId</c> no es del tipo base
    /// <c>microsoft.graph.attachment</c> sino de <c>fileAttachment</c>, y no se ha podido comprobar contra Graph real si el
    /// <c>$select</c> dentro del <c>$expand</c> lo acepta con el nombre cualificado, sin cualificar o ninguna de las dos formas
    /// (HIPÓTESIS, ver los huecos de la PR). Una lectura que Graph rechaza con 400 se repite con el siguiente nivel: el último
    /// es literalmente el <c>$select</c> que se pedía antes de distinguir las imágenes en línea (sin <c>isInline</c> ni
    /// <c>contentId</c>), y sin <c>contentId</c> ningún adjunto es en línea (cuenta), que es la dirección segura. Así un
    /// <c>$select</c> mal formado nunca deja sin ingerir los correos.
    /// </summary>
    private static readonly string[] SelectsAdjuntos =
    [
        "id,name,contentType,size,isInline,microsoft.graph.fileAttachment/contentId",
        "id,name,contentType,size,isInline,contentId",
        "id,name,contentType,size",
    ];

    private async Task<HttpResponseMessage> EnviarLecturaMensajeAsync(
        string accessToken, string urlSinAdjuntos, string mensajeId, CancellationToken cancellationToken)
    {
        for (var nivel = 0; ; nivel++)
        {
            using var peticion = NuevaPeticionGraph(HttpMethod.Get, urlSinAdjuntos + SelectsAdjuntos[nivel] + ")", accessToken);
            var respuesta = await EnviarPeticionGraphAsync(peticion, cancellationToken);
            if (respuesta.StatusCode != System.Net.HttpStatusCode.BadRequest || nivel == SelectsAdjuntos.Length - 1)
                return respuesta;

            logger.LogWarning(
                "Microsoft Graph rechazó con 400 la lectura del mensaje {MensajeId} pidiendo {Campos}: se repite con menos campos de adjunto.",
                mensajeId, SelectsAdjuntos[nivel]);
            respuesta.Dispose();
        }
    }

    // Solo se devuelve la colección entera. Un 404 de una página tampoco acredita que se haya borrado el mensaje.
    private async Task<IReadOnlyList<AdjuntoDetalleGraph>?> CompletarAdjuntosAsync(
        string accessToken, string urlMensaje, IReadOnlyList<AdjuntoDetalleGraph>? primera, JsonElement enlace,
        CancellationToken cancellationToken)
    {
        if (primera is null) return null;
        var coleccion = new Uri(urlMensaje + "/attachments");
        var consultas = new HashSet<string>(StringComparer.Ordinal);
        var adjuntos = primera.ToList();
        using var plazo = new CancellationTokenSource(PlazoContinuacionesAdjuntos, _reloj);
        using var lectura = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, plazo.Token);
        var token = lectura.Token;
        try
        {
            while (true)
            {
                token.ThrowIfCancellationRequested();
                if (enlace.ValueKind != JsonValueKind.String
                    || !Uri.TryCreate(enlace.GetString(), UriKind.Absolute, out var siguiente)
                    || !siguiente.IsWellFormedOriginalString()
                    || siguiente.Scheme != coleccion.Scheme || siguiente.Host != coleccion.Host || siguiente.Port != coleccion.Port
                    || siguiente.UserInfo.Length != 0 || siguiente.Fragment.Length != 0
                    || !siguiente.Segments.Select(Uri.UnescapeDataString).SequenceEqual(
                        coleccion.Segments.Select(Uri.UnescapeDataString), StringComparer.Ordinal)
                    || siguiente.Query.Length <= 1 || !consultas.Add(siguiente.Query))
                    return null;

                // La ruta y el destino proceden siempre de la petición original. Solo el cursor es opaco.
                using var peticion = NuevaPeticionGraph(HttpMethod.Get, coleccion.AbsoluteUri + siguiente.Query, accessToken);
                using var respuesta = await EnviarPeticionGraphAsync(peticion, token);
                token.ThrowIfCancellationRequested();
                if (respuesta.StatusCode != System.Net.HttpStatusCode.OK) return null;
                using var pagina = await JsonDocument.ParseAsync(
                    await respuesta.Content.ReadAsStreamAsync(token), cancellationToken: token);
                var raiz = pagina.RootElement;
                if (raiz.ValueKind != JsonValueKind.Object || !raiz.TryGetProperty("value", out var filas)
                    || filas.ValueKind != JsonValueKind.Array)
                    return null;
                foreach (var fila in filas.EnumerateArray())
                {
                    token.ThrowIfCancellationRequested();
                    var adjunto = fila.Deserialize<AdjuntoDetalleGraph>(OpcionesJsonWeb);
                    if (adjunto is null || string.IsNullOrWhiteSpace(adjunto.Id)) return null;
                    adjuntos.Add(adjunto);
                }
                token.ThrowIfCancellationRequested();
                if (!raiz.TryGetProperty("@odata.nextLink", out var proxima) || proxima.ValueKind == JsonValueKind.Null)
                    return adjuntos;
                enlace = proxima.Clone();
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or JsonException or NotSupportedException
            or InvalidOperationException or Polly.ExecutionRejectedException or OperationCanceledException
            || TiempoAgotadoDeProveedor.Es(ex, cancellationToken))
        {
            cancellationToken.ThrowIfCancellationRequested();
            return null;
        }
    }

    /// <summary>Las mismas opciones que usa <c>ReadFromJsonAsync</c> (nombres en camelCase, sin distinguir mayúsculas).</summary>
    private static readonly JsonSerializerOptions OpcionesJsonWeb = new(JsonSerializerDefaults.Web);

    /// <summary>El primer campo obligatorio que falta (ver <see cref="CodigosErrorMicrosoft365.MensajeIncompleto"/>), o null.</summary>
    private static string? CampoObligatorioAusente(MensajeDetalleGraph mensaje)
    {
        if (string.IsNullOrWhiteSpace(mensaje.From?.EmailAddress?.Address))
            return "from.emailAddress.address";
        if (mensaje.ReceivedDateTime is null)
            return "receivedDateTime";
        if (string.IsNullOrWhiteSpace(mensaje.ConversationId))
            return "conversationId";
        if (mensaje.Body?.Content is null)
            return "body.content";
        if (mensaje.Attachments is null || (mensaje.HasAttachments == true && mensaje.Attachments.Count == 0))
            return "attachments";
        if (mensaje.Attachments.Any(a => string.IsNullOrWhiteSpace(a?.Id)))
            return "attachments[].id";
        return null;
    }

    /// <summary>
    /// El que se da a un adjunto que llega sin nombre. Es de quien lo envió y no va a cambiar al volver a leerlo, así que no
    /// retiene el correo. No lleva extensión: no se declara un tipo que el remitente no declaró.
    /// </summary>
    private const string NombreAdjuntoSinNombre = "(adjunto sin nombre)";

    private const string CodigoMensajeNoEncontrado = CodigosErrorMicrosoft365.MensajeNoEncontrado;

    /// <summary>Código de Graph (Exchange) para un elemento que no está en el buzón; el del buzón inexistente es otro.</summary>
    internal const string CodigoGraphElementoNoEncontrado = "ErrorItemNotFound";

    public async Task<Result<byte[]>> ObtenerContenidoAdjuntoAsync(
        string accessToken, BuzonGraph buzon, string mensajeId, string adjuntoExternoId, CancellationToken cancellationToken)
    {
        // $value devuelve el binario crudo — a diferencia de $select=contentBytes
        // (que envolvía el contenido en JSON como base64, con ~33% de
        // amplificación más el propio JSON completo en memoria antes de poder
        // empezar a decodificar nada), esto permite copiar con límite real
        // mientras se descarga en vez de confiar solo en el tamaño declarado
        // por el llamador (auditoría módulo 6).
        var url = $"{RutaBuzon(buzon)}/messages/" +
            $"{Uri.EscapeDataString(mensajeId)}/attachments/{Uri.EscapeDataString(adjuntoExternoId)}/$value";
        using var peticion = NuevaPeticionGraph(HttpMethod.Get, url, accessToken);

        try
        {
            using var respuesta = await EnviarPeticionGraphAsync(peticion, cancellationToken, leerCuerpoDeExito: false);
            if (!respuesta.IsSuccessStatusCode)
                return Result.Fallo<byte[]>(Error.Crear(
                    // Un enlace a un archivo de la nube no tiene contenido que descargar: repetirlo no sirve. Un 404 no basta para
                    // decirlo, porque también lo da un buzón que Graph no encuentra por un momento.
                    respuesta.StatusCode is System.Net.HttpStatusCode.BadRequest or System.Net.HttpStatusCode.MethodNotAllowed
                        or System.Net.HttpStatusCode.Gone
                        ? CodigosErrorMicrosoft365.AdjuntoNoDescargable
                        : "Integraciones.Microsoft365.ErrorApi",
                    "No pudimos descargar este adjunto."));

            // Se pidió el archivo entero. El final de un intervalo también es un fin de flujo limpio.
            if (respuesta.StatusCode != System.Net.HttpStatusCode.OK || respuesta.Content.Headers.ContentRange is not null)
                return Result.Fallo<byte[]>(Error.Crear(
                    CodigosErrorMicrosoft365.Transitorio, "Microsoft devolvió el adjunto incompleto."));

            var contenido = await respuesta.Content.LeerConPlazoAsync(
                LimitesAdjuntosCorreo.TamanoMaximoDescargaBytes, _reloj, cancellationToken);
            if (contenido is null)
                return Result.Fallo<byte[]>(Error.Crear(
                    CodigosErrorMicrosoft365.AdjuntoDemasiadoGrande, "El adjunto supera el tamaño máximo admitido."));

            return Result.Exito(contenido);
        }
        catch (HttpRequestException ex)
        {
            logger.LogError("Fallo de red al descargar el adjunto {AdjuntoId} del mensaje {MensajeId} vía Microsoft Graph. {Diagnostico}",
                adjuntoExternoId, mensajeId, DiagnosticoExcepcion.Describir(ex));
            return Result.Fallo<byte[]>(Error.Crear("Integraciones.Microsoft365.ErrorRed", "No pudimos conectar con Microsoft."));
        }
        catch (Exception ex) when (TiempoAgotadoDeProveedor.Es(ex, cancellationToken))
        {
            logger.LogError("Microsoft Graph no respondió a tiempo al descargar el adjunto {AdjuntoId} del mensaje {MensajeId}. {Diagnostico}",
                adjuntoExternoId, mensajeId, DiagnosticoExcepcion.Describir(ex));
            return Result.Fallo<byte[]>(ErrorTiempoAgotado);
        }
    }

    public async Task<Result<IReadOnlyList<CarpetaGraphDto>>> ListarCarpetasAsync(
        string accessToken, BuzonGraph buzon, Func<CancellationToken, Task<bool>> puertaEntrePeticiones, CancellationToken cancellationToken)
    {
        const string seleccion = "$select=id,displayName,parentFolderId,unreadItemCount,totalItemCount";

        try
        {
            var carpetasNivel1 = await ObtenerPaginaCarpetasAsync(
                accessToken, $"{RutaBuzon(buzon)}/mailFolders?{seleccion}&$top=100", cancellationToken);
            if (carpetasNivel1.EsFallido)
                return Result.Fallo<IReadOnlyList<CarpetaGraphDto>>(carpetasNivel1.Error);

            var resultado = new List<CarpetaGraphDto>(carpetasNivel1.Valor);

            // Un nivel de hijas por carpeta — suficiente para la estructura
            // real de un buzón de gestión CAE (ver comentario de la interfaz).
            foreach (var carpeta in carpetasNivel1.Valor)
            {
                // Puerta antes de cada petición de hijas: la conexión pudo pasar a ConError o desconectarse mientras
                // tanto, y entonces no se sigue leyendo el buzón ni se devuelve lo ya leído.
                if (!await PasaPuertaAsync(puertaEntrePeticiones, cancellationToken))
                {
                    logger.LogWarning("La conexión dejó de estar operativa mientras se listaban las carpetas del buzón: se corta.");
                    return Result.Fallo<IReadOnlyList<CarpetaGraphDto>>(ErroresBuzonSinVerificar.Crear());
                }

                var hijas = await ObtenerPaginaCarpetasAsync(
                    accessToken,
                    $"{RutaBuzon(buzon)}/mailFolders/{Uri.EscapeDataString(carpeta.CarpetaExternoId)}/childFolders?{seleccion}&$top=100",
                    cancellationToken);

                if (hijas.EsExitoso)
                    resultado.AddRange(hijas.Valor);
            }

            return Result.Exito<IReadOnlyList<CarpetaGraphDto>>(resultado);
        }
        catch (HttpRequestException ex)
        {
            logger.LogError("Fallo de red al listar carpetas del buzón vía Microsoft Graph. {Diagnostico}", DiagnosticoExcepcion.Describir(ex));
            return Result.Fallo<IReadOnlyList<CarpetaGraphDto>>(Error.Crear("Integraciones.Microsoft365.ErrorRed", "No pudimos conectar con Microsoft."));
        }
        catch (Exception ex) when (TiempoAgotadoDeProveedor.Es(ex, cancellationToken))
        {
            logger.LogError("Microsoft Graph no respondió a tiempo al listar carpetas del buzón. {Diagnostico}", DiagnosticoExcepcion.Describir(ex));
            return Result.Fallo<IReadOnlyList<CarpetaGraphDto>>(ErrorTiempoAgotado);
        }
    }

    private async Task<Result<IReadOnlyList<CarpetaGraphDto>>> ObtenerPaginaCarpetasAsync(string accessToken, string url, CancellationToken cancellationToken)
    {
        using var peticion = NuevaPeticionGraph(HttpMethod.Get, url, accessToken);
        using var respuesta = await EnviarPeticionGraphAsync(peticion, cancellationToken);

        if (!respuesta.IsSuccessStatusCode)
            return Result.Fallo<IReadOnlyList<CarpetaGraphDto>>(Error.Crear("Integraciones.Microsoft365.ErrorApi", "No pudimos leer las carpetas del buzón."));

        var lista = await respuesta.Content.ReadFromJsonAsync<ListaCarpetasGraph>(cancellationToken);
        var carpetas = (lista?.Value ?? [])
            .Where(c => !string.IsNullOrWhiteSpace(c.Id) && !string.IsNullOrWhiteSpace(c.DisplayName))
            .Select(c => new CarpetaGraphDto(c.Id!, c.DisplayName!, c.ParentFolderId, c.UnreadItemCount ?? 0, c.TotalItemCount ?? 0))
            .ToList();

        return Result.Exito<IReadOnlyList<CarpetaGraphDto>>(carpetas);
    }

    public async Task<Result<IReadOnlyList<MensajeResumenGraphDto>>> ListarMensajesAsync(
        string accessToken, BuzonGraph buzon, string carpetaExternoId, int top, int skip, CancellationToken cancellationToken)
    {
        var url = $"{RutaBuzon(buzon)}/mailFolders/{Uri.EscapeDataString(carpetaExternoId)}/messages" +
            "?$select=id,subject,from,receivedDateTime,conversationId,hasAttachments" +
            $"&$orderby=receivedDateTime desc&$top={top}&$skip={skip}";
        using var peticion = NuevaPeticionGraph(HttpMethod.Get, url, accessToken);

        try
        {
            using var respuesta = await EnviarPeticionGraphAsync(peticion, cancellationToken);
            if (!respuesta.IsSuccessStatusCode)
                return Result.Fallo<IReadOnlyList<MensajeResumenGraphDto>>(Error.Crear("Integraciones.Microsoft365.ErrorApi", "No pudimos leer el historial de esta carpeta."));

            var lista = await respuesta.Content.ReadFromJsonAsync<ListaMensajesResumenGraph>(cancellationToken);
            var mensajes = (lista?.Value ?? [])
                .Where(m => !string.IsNullOrWhiteSpace(m.Id))
                .Select(m => new MensajeResumenGraphDto(
                    MensajeExternoId: m.Id!,
                    HiloExternoId: m.ConversationId ?? m.Id!,
                    Asunto: string.IsNullOrWhiteSpace(m.Subject) ? "(sin asunto)" : m.Subject,
                    Remitente: m.From?.EmailAddress?.Address ?? "desconocido@microsoft365.local",
                    FechaUtc: m.ReceivedDateTime ?? DateTime.UtcNow,
                    TieneAdjuntos: m.HasAttachments ?? false))
                .ToList();

            return Result.Exito<IReadOnlyList<MensajeResumenGraphDto>>(mensajes);
        }
        catch (HttpRequestException ex)
        {
            logger.LogError("Fallo de red al listar mensajes de la carpeta {CarpetaId} vía Microsoft Graph. {Diagnostico}",
                carpetaExternoId, DiagnosticoExcepcion.Describir(ex));
            return Result.Fallo<IReadOnlyList<MensajeResumenGraphDto>>(Error.Crear("Integraciones.Microsoft365.ErrorRed", "No pudimos conectar con Microsoft."));
        }
        catch (Exception ex) when (TiempoAgotadoDeProveedor.Es(ex, cancellationToken))
        {
            logger.LogError("Microsoft Graph no respondió a tiempo al listar mensajes de la carpeta {CarpetaId}. {Diagnostico}",
                carpetaExternoId, DiagnosticoExcepcion.Describir(ex));
            return Result.Fallo<IReadOnlyList<MensajeResumenGraphDto>>(ErrorTiempoAgotado);
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException or InvalidOperationException)
        {
            logger.LogError("Microsoft Graph devolvió un historial ilegible de la carpeta {CarpetaId}. {Diagnostico}",
                carpetaExternoId, DiagnosticoExcepcion.Describir(ex));
            return Result.Fallo<IReadOnlyList<MensajeResumenGraphDto>>(Error.Crear("Integraciones.Microsoft365.ErrorApi", "No pudimos leer el historial de esta carpeta."));
        }
    }

    public async Task<Result<SuscripcionGraphDto>> CrearSuscripcionAsync(
        string accessToken, BuzonGraph buzon, string notificationUrl, string clientState, CancellationToken cancellationToken)
    {
        // Microsoft Learn (outlook-change-notifications-overview, «Request permissions»): un buzón
        // compartido solo se puede suscribir con permiso de aplicación, así que el accessToken de un
        // compartido es el de aplicación de su directorio; el del buzón propio es el delegado.
        var expiracion = DateTime.UtcNow.Add(DuracionMaximaSuscripcion);
        var solicitud = new SolicitudSuscripcionGraph(
            "created,updated", notificationUrl, $"{RecursoBuzon(buzon)}/mailFolders('Inbox')/messages", expiracion, clientState);

        using var peticion = NuevaPeticionGraph(HttpMethod.Post, "https://graph.microsoft.com/v1.0/subscriptions", accessToken);
        peticion.Content = JsonContent.Create(solicitud);

        try
        {
            using var respuesta = await EnviarPeticionGraphAsync(peticion, cancellationToken);
            if (!respuesta.IsSuccessStatusCode)
            {
                var cuerpoError = await respuesta.Content.ReadAsStringAsync(cancellationToken);
                logger.LogError(
                    "Microsoft Graph devolvió {StatusCode} al crear la suscripción del buzón: {CodigoError}",
                    (int)respuesta.StatusCode, CodigoErrorGraph.Extraer(cuerpoError));
                // 429/5xx es transitorio: rehabilitar una conexión espera en vez de dejarla en ConError
                // (SuscripcionAlRehabilitarService). El resto (403, 400 de validación del webhook) es definitivo.
                return Result.Fallo<SuscripcionGraphDto>(EsRespuestaTransitoria(respuesta.StatusCode)
                    ? ErrorTransitorio
                    : Error.Crear("Integraciones.Microsoft365.ErrorSuscripcion", "No pudimos activar las notificaciones de este buzón."));
            }

            var suscripcion = await respuesta.Content.ReadFromJsonAsync<SuscripcionDetalleGraph>(cancellationToken);
            if (suscripcion?.Id is null || suscripcion.ExpirationDateTime is null)
                return Result.Fallo<SuscripcionGraphDto>(ErrorTransitorio);

            return Result.Exito(new SuscripcionGraphDto(suscripcion.Id, suscripcion.ExpirationDateTime.Value));
        }
        catch (HttpRequestException ex)
        {
            logger.LogError("Fallo de red al crear la suscripción del buzón vía Microsoft Graph. {Diagnostico}", DiagnosticoExcepcion.Describir(ex));
            return Result.Fallo<SuscripcionGraphDto>(Error.Crear(CodigosErrorMicrosoft365.ErrorRed, "No pudimos conectar con Microsoft."));
        }
        catch (Exception ex) when (TiempoAgotadoDeProveedor.Es(ex, cancellationToken))
        {
            logger.LogError("Microsoft Graph no respondió a tiempo al crear la suscripción del buzón. {Diagnostico}", DiagnosticoExcepcion.Describir(ex));
            return Result.Fallo<SuscripcionGraphDto>(ErrorTiempoAgotado);
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException)
        {
            // Un 200 ilegible no dice si la suscripción existe: transitorio, para no dejar la conexión en ConError.
            logger.LogError("Microsoft Graph devolvió una suscripción ilegible. {Diagnostico}", DiagnosticoExcepcion.Describir(ex));
            return Result.Fallo<SuscripcionGraphDto>(ErrorTransitorio);
        }
    }

    public string? UrlNotificacion(Guid conexionId) =>
        string.IsNullOrWhiteSpace(opciones.Value.UrlPublicaBase)
            ? null
            : $"{opciones.Value.UrlPublicaBase.TrimEnd('/')}/api/integraciones/webhooks/microsoft365/{conexionId}";

    public async Task<Result<SuscripcionGraphDto>> RenovarSuscripcionAsync(
        string accessToken, string graphSubscriptionId, CancellationToken cancellationToken)
    {
        var expiracion = DateTime.UtcNow.Add(DuracionMaximaSuscripcion);
        using var peticion = NuevaPeticionGraph(
            HttpMethod.Patch, $"https://graph.microsoft.com/v1.0/subscriptions/{Uri.EscapeDataString(graphSubscriptionId)}", accessToken);
        peticion.Content = JsonContent.Create(new SolicitudRenovacionGraph(expiracion));

        try
        {
            using var respuesta = await EnviarPeticionGraphAsync(peticion, cancellationToken);
            if (!respuesta.IsSuccessStatusCode)
            {
                var cuerpoError = await respuesta.Content.ReadAsStringAsync(cancellationToken);
                logger.LogError(
                    "Microsoft Graph devolvió {StatusCode} al renovar la suscripción {SubscriptionId}: {CodigoError}",
                    (int)respuesta.StatusCode, graphSubscriptionId, CodigoErrorGraph.Extraer(cuerpoError));
                return Result.Fallo<SuscripcionGraphDto>(EsRespuestaTransitoria(respuesta.StatusCode)
                    ? ErrorTransitorio
                    : Error.Crear("Integraciones.Microsoft365.ErrorSuscripcion", "No pudimos renovar las notificaciones de este buzón."));
            }

            return Result.Exito(new SuscripcionGraphDto(graphSubscriptionId, expiracion));
        }
        catch (HttpRequestException ex)
        {
            logger.LogError("Fallo de red al renovar la suscripción {SubscriptionId} vía Microsoft Graph. {Diagnostico}",
                graphSubscriptionId, DiagnosticoExcepcion.Describir(ex));
            return Result.Fallo<SuscripcionGraphDto>(Error.Crear("Integraciones.Microsoft365.ErrorRed", "No pudimos conectar con Microsoft."));
        }
        catch (Exception ex) when (TiempoAgotadoDeProveedor.Es(ex, cancellationToken))
        {
            logger.LogError("Microsoft Graph no respondió a tiempo al renovar la suscripción {SubscriptionId}. {Diagnostico}",
                graphSubscriptionId, DiagnosticoExcepcion.Describir(ex));
            return Result.Fallo<SuscripcionGraphDto>(ErrorTiempoAgotado);
        }
    }

    public async Task<Result> EliminarSuscripcionAsync(string accessToken, string graphSubscriptionId, CancellationToken cancellationToken)
    {
        using var peticion = NuevaPeticionGraph(
            HttpMethod.Delete, $"https://graph.microsoft.com/v1.0/subscriptions/{Uri.EscapeDataString(graphSubscriptionId)}", accessToken);

        try
        {
            using var respuesta = await EnviarPeticionGraphAsync(peticion, cancellationToken, leerCuerpoDeExito: false);
            if (respuesta.IsSuccessStatusCode || respuesta.StatusCode == System.Net.HttpStatusCode.NotFound)
                return Result.Exito(); // ya no existe también cuenta como "eliminada"

            var cuerpoError = await respuesta.Content.ReadAsStringAsync(cancellationToken);
            logger.LogError(
                "Microsoft Graph devolvió {StatusCode} al eliminar la suscripción {SubscriptionId}: {CodigoError}",
                (int)respuesta.StatusCode, graphSubscriptionId, CodigoErrorGraph.Extraer(cuerpoError));
            return Result.Fallo(Error.Crear("Integraciones.Microsoft365.ErrorSuscripcion", "No pudimos eliminar la suscripción en Microsoft."));
        }
        catch (HttpRequestException ex)
        {
            logger.LogError("Fallo de red al eliminar la suscripción {SubscriptionId} vía Microsoft Graph. {Diagnostico}",
                graphSubscriptionId, DiagnosticoExcepcion.Describir(ex));
            return Result.Fallo(Error.Crear("Integraciones.Microsoft365.ErrorRed", "No pudimos conectar con Microsoft."));
        }
        catch (Exception ex) when (TiempoAgotadoDeProveedor.Es(ex, cancellationToken))
        {
            // Resultado incierto: el borrado pudo llegar o no. Quien desconecta lo trata como fallido y deja la marca.
            logger.LogError("Microsoft Graph no respondió a tiempo al eliminar la suscripción {SubscriptionId}. {Diagnostico}",
                graphSubscriptionId, DiagnosticoExcepcion.Describir(ex));
            return Result.Fallo(ErrorTiempoAgotado);
        }
    }

    /// <summary>
    /// Tamaño de página del listado de la recuperación del hueco: el máximo que Graph admite en <c>messages</c>. Con
    /// <c>$select=id,receivedDateTime</c> la página es ligera.
    /// </summary>
    internal const int TamanoPaginaRecuperacion = 1000;

    private static readonly Error ErrorListadoIlegible =
        Error.Crear("Integraciones.Microsoft365.ErrorApi", "Microsoft 365 devolvió un listado de la carpeta Inbox ilegible.");

    public async Task<Result<PaginaMensajesRecibidosGraphDto>> ListarRecibidosDesdeAsync(
        string accessToken, BuzonGraph buzon, DateTime desdeUtc, CancellationToken cancellationToken)
    {
        // Siempre la primera página de una consulta por fecha, nunca el @odata.nextLink: la continuación de Graph es
        // posicional ($skip), y si entre dos páginas sale de la carpeta un mensaje ya leído, salta uno sin leer. Se redondea
        // hacia abajo al segundo: leer de más se deduplica, leer de menos perdería correo.
        var desde = DateTime.SpecifyKind(desdeUtc, DateTimeKind.Utc).ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", System.Globalization.CultureInfo.InvariantCulture);
        var url = $"{RutaBuzon(buzon)}/mailFolders('Inbox')/messages" +
            "?$select=id,receivedDateTime" +
            $"&$filter={Uri.EscapeDataString($"receivedDateTime ge {desde}")}" +
            "&$orderby=receivedDateTime asc" +
            $"&$top={TamanoPaginaRecuperacion}";

        return await PedirPaginaRecibidosAsync(url, accessToken, LeerPaginaRecibidos, cancellationToken);
    }

    public async Task<Result<PaginaMensajesRecibidosGraphDto>> ListarRecibidosEnSegundoAsync(
        string accessToken, BuzonGraph buzon, DateTime segundoUtc, string? despuesDeId, CancellationToken cancellationToken)
    {
        var segundo = DateTime.SpecifyKind(segundoUtc, DateTimeKind.Utc);
        if (segundo.Ticks % TimeSpan.TicksPerSecond != 0)
            throw new ArgumentException("El segundo del cursor compuesto no lleva fracción.", nameof(segundoUtc));

        // Las dos propiedades del $orderby, receivedDateTime e id, también en el $filter y en el mismo orden: Graph rechaza
        // (InefficientFilter) un $orderby con una propiedad que el $filter no nombra. Por eso la primera página del segundo
        // pide id gt '' (todo Id es posterior a la cadena vacía). Con eq, ordenar por recepción y luego por Id es ordenar
        // por Id.
        var filtro = $"receivedDateTime eq {FormatoSegundoGraph(segundo)}" +
            $" and id gt '{(despuesDeId ?? string.Empty).Replace("'", "''", StringComparison.Ordinal)}'";
        var url = $"{RutaBuzon(buzon)}/mailFolders('Inbox')/messages" +
            "?$select=id,receivedDateTime" +
            $"&$filter={Uri.EscapeDataString(filtro)}" +
            $"&$orderby={Uri.EscapeDataString("receivedDateTime asc,id asc")}" +
            $"&$top={TamanoPaginaRecuperacion}";

        return await PedirPaginaRecibidosAsync(
            url, accessToken, cuerpo => LeerPaginaRecibidosEnSegundo(cuerpo, segundo, despuesDeId), cancellationToken);
    }

    private static string FormatoSegundoGraph(DateTime segundoUtc) =>
        segundoUtc.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", System.Globalization.CultureInfo.InvariantCulture);

    private async Task<Result<PaginaMensajesRecibidosGraphDto>> PedirPaginaRecibidosAsync(
        string url, string accessToken, Func<string, PaginaMensajesRecibidosGraphDto?> leer, CancellationToken cancellationToken)
    {
        try
        {
            using var peticion = NuevaPeticionGraph(HttpMethod.Get, url, accessToken);
            using var respuesta = await EnviarPeticionGraphAsync(peticion, cancellationToken);
            if (!respuesta.IsSuccessStatusCode)
            {
                var error = EsRespuestaTransitoria(respuesta.StatusCode)
                    ? ConEsperaPedida(ErrorTransitorio, respuesta)
                    : Error.Crear("Integraciones.Microsoft365.ErrorApi", "No pudimos leer la carpeta Inbox del buzón.");
                return Result.Fallo<PaginaMensajesRecibidosGraphDto>(error);
            }

            var cuerpo = await respuesta.Content.ReadAsStringAsync(cancellationToken);
            return leer(cuerpo) is { } pagina
                ? Result.Exito(pagina)
                : Result.Fallo<PaginaMensajesRecibidosGraphDto>(ErrorListadoIlegible);
        }
        catch (HttpRequestException ex)
        {
            logger.LogError("Fallo de red al listar la carpeta Inbox para recuperar el hueco de correo. {Diagnostico}", DiagnosticoExcepcion.Describir(ex));
            return Result.Fallo<PaginaMensajesRecibidosGraphDto>(Error.Crear("Integraciones.Microsoft365.ErrorRed", "No pudimos conectar con Microsoft."));
        }
        catch (Exception ex) when (TiempoAgotadoDeProveedor.Es(ex, cancellationToken))
        {
            logger.LogError("Microsoft Graph no respondió a tiempo al listar la carpeta Inbox para recuperar el hueco. {Diagnostico}",
                DiagnosticoExcepcion.Describir(ex));
            return Result.Fallo<PaginaMensajesRecibidosGraphDto>(ErrorTiempoAgotado);
        }
    }

    /// <summary>
    /// Una página legible: un objeto con un array <c>value</c> cuyos elementos traen <c>id</c> y <c>receivedDateTime</c>, y
    /// como mucho un <c>@odata.nextLink</c> de texto, que solo dice si hay más (no se sigue). Cualquier otra cosa (un
    /// <c>{}</c>, un <c>null</c>, un elemento a medias) devuelve null: el llamador lo trata como fallo y la marca se queda.
    /// </summary>
    internal static PaginaMensajesRecibidosGraphDto? LeerPaginaRecibidos(string cuerpo)
    {
        try
        {
            using var documento = JsonDocument.Parse(cuerpo);
            var raiz = documento.RootElement;
            if (raiz.ValueKind != JsonValueKind.Object
                || !raiz.TryGetProperty("value", out var valor) || valor.ValueKind != JsonValueKind.Array)
                return null;

            var mensajes = new List<MensajeRecibidoGraphDto>(valor.GetArrayLength());
            foreach (var elemento in valor.EnumerateArray())
            {
                if (elemento.ValueKind != JsonValueKind.Object
                    || !elemento.TryGetProperty("id", out var id) || id.ValueKind != JsonValueKind.String
                    || string.IsNullOrWhiteSpace(id.GetString())
                    || !elemento.TryGetProperty("receivedDateTime", out var recibido) || recibido.ValueKind != JsonValueKind.String
                    || !DateTimeOffset.TryParse(recibido.GetString(), System.Globalization.CultureInfo.InvariantCulture,
                        System.Globalization.DateTimeStyles.AssumeUniversal, out var recibidoUtc))
                    return null;

                // El cursor pasa a la recepción máxima de la página, lo que solo es seguro si la página es un prefijo del
                // listado ordenado: una página fuera de orden es ilegible.
                if (mensajes.Count > 0 && recibidoUtc.UtcDateTime < mensajes[^1].RecibidoUtc)
                    return null;

                mensajes.Add(new MensajeRecibidoGraphDto(id.GetString()!, recibidoUtc.UtcDateTime));
            }

            var hayMas = false;
            if (raiz.TryGetProperty("@odata.nextLink", out var enlace))
            {
                if (enlace.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(enlace.GetString()))
                    return null;
                hayMas = true;
            }

            return new PaginaMensajesRecibidosGraphDto(mensajes, hayMas);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// Issue #2263: una página legible del recorrido por Id de un segundo, además de lo que exige
    /// <see cref="LeerPaginaRecibidos"/>: todos los mensajes recibidos exactamente en <paramref name="segundoUtc"/>, con Ids
    /// que crecen estrictamente en orden ordinal y posteriores a <paramref name="despuesDeId"/>. El desempate guarda el
    /// último Id de la página y la página siguiente pide los posteriores; si Graph no aplicó el filtro o el orden que se
    /// pidió, o ordena con otra comparación, avanzar por ese Id podría saltar correo, así que la página es ilegible y la
    /// recuperación falla cerrado.
    /// </summary>
    internal static PaginaMensajesRecibidosGraphDto? LeerPaginaRecibidosEnSegundo(string cuerpo, DateTime segundoUtc, string? despuesDeId)
    {
        if (LeerPaginaRecibidos(cuerpo) is not { } pagina)
            return null;

        var anterior = despuesDeId;
        foreach (var mensaje in pagina.Mensajes)
        {
            if (mensaje.RecibidoUtc != segundoUtc
                || (anterior is not null && string.CompareOrdinal(mensaje.MensajeExternoId, anterior) <= 0)
                || mensaje.MensajeExternoId.Contains('|'))
                return null;
            anterior = mensaje.MensajeExternoId;
        }

        return pagina;
    }

    public string ConstruirPayloadRecuperacion(IReadOnlyList<string> mensajeIds)
    {
        if (mensajeIds.Count == 0 || mensajeIds.Any(string.IsNullOrWhiteSpace))
            throw new ArgumentException("El evento de recuperación necesita al menos un Id de mensaje válido.", nameof(mensajeIds));

        return JsonSerializer.Serialize(new { value = mensajeIds.Select(id => new { resourceData = new { id } }) });
    }

    public IReadOnlyList<string?> ExtraerMensajeIdsDeNotificacion(string payloadJson)
    {
        try
        {
            var notificacion = JsonSerializer.Deserialize<NotificacionesGraph>(payloadJson);
            return notificacion?.Value?
                .Select(n => n?.ResourceData?.Id)
                .Select(id => string.IsNullOrWhiteSpace(id) ? null : id)
                .ToList() ?? [];
        }
        catch (JsonException ex)
        {
            logger.LogWarning("El cuerpo de la notificación de webhook de Microsoft Graph no es JSON válido. {Diagnostico}",
                DiagnosticoExcepcion.Describir(ex));
            return [];
        }
    }

    public string? ExtraerClientStateDeNotificacion(string payloadJson)
        => ExtraerNotificacionHomogenea(payloadJson)?.ClientState;

    public string? ExtraerSubscriptionIdDeNotificacion(string payloadJson)
        => ExtraerNotificacionHomogenea(payloadJson)?.SubscriptionId;

    private NotificacionGraph? ExtraerNotificacionHomogenea(string payloadJson)
    {
        try
        {
            var notificacion = JsonSerializer.Deserialize<NotificacionesGraph>(payloadJson);
            var primera = notificacion?.Value?.FirstOrDefault();
            if (primera is null || string.IsNullOrWhiteSpace(primera.ClientState) ||
                string.IsNullOrWhiteSpace(primera.SubscriptionId))
                return null;

            var secreto = Encoding.UTF8.GetBytes(primera.ClientState);
            foreach (var elemento in notificacion!.Value!)
            {
                if (elemento is null || string.IsNullOrWhiteSpace(elemento.ClientState) ||
                    !CryptographicOperations.FixedTimeEquals(secreto, Encoding.UTF8.GetBytes(elemento.ClientState)) ||
                    !string.Equals(primera.SubscriptionId, elemento.SubscriptionId, StringComparison.Ordinal))
                    return null;
            }

            return primera;
        }
        catch (JsonException ex)
        {
            logger.LogWarning("El cuerpo de la notificación de webhook de Microsoft Graph no es JSON válido. {Diagnostico}",
                DiagnosticoExcepcion.Describir(ex));
            return null;
        }
    }

    private async Task<HttpResponseMessage> EnviarPeticionGraphAsync(
        HttpRequestMessage peticion, CancellationToken cancellationToken,
        bool leerCuerpoDeExito = true)
    {
        if (peticion.RequestUri?.AbsolutePath.StartsWith("/v1.0/users/", StringComparison.OrdinalIgnoreCase) != true)
            return await httpClient.EnviarConPlazoDeCuerpoAsync(peticion, _reloj, cancellationToken, leerCuerpoDeExito);

        // Graph necesita la dirección en la URI de transporte. La traza usa una plantilla fija y el filtro
        // excluye la instrumentación automática de la petición original, antes de que entre al pipeline HTTP.
        PeticionConIdentificadoresEnLaRuta.Marcar(peticion);
        using var envioMarcado = PeticionConIdentificadoresEnLaRuta.Enviando();
        using var actividad = Observabilidad.ActivitySource.StartActivity("Microsoft Graph buzón compartido", ActivityKind.Client);
        actividad?.SetTag("url.template", "/v1.0/users/{buzon}");
        actividad?.SetTag("server.address", "graph.microsoft.com");
        actividad?.SetTag("http.request.method", peticion.Method.Method);

        try
        {
            var respuesta = await httpClient.EnviarConPlazoDeCuerpoAsync(peticion, _reloj, cancellationToken, leerCuerpoDeExito);
            actividad?.SetTag("http.response.status_code", (int)respuesta.StatusCode);
            if ((int)respuesta.StatusCode >= 400)
                actividad?.SetStatus(ActivityStatusCode.Error);
            return respuesta;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            actividad?.SetTag("error.type", ex.GetType().Name);
            actividad?.SetStatus(ActivityStatusCode.Error);
            throw;
        }
    }

    private static HttpRequestMessage NuevaPeticionGraph(HttpMethod metodo, string url, string accessToken)
    {
        var peticion = new HttpRequestMessage(metodo, url);
        peticion.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        peticion.Headers.Add("Prefer", "IdType=\"ImmutableId\"");
        return peticion;
    }

    private sealed record RespuestaTokenGraph(
        [property: JsonPropertyName("access_token")] string? AccessToken,
        [property: JsonPropertyName("refresh_token")] string? RefreshToken,
        [property: JsonPropertyName("expires_in")] int? ExpiresIn);

    private sealed record PerfilGraph(
        [property: JsonPropertyName("mail")] string? Mail,
        [property: JsonPropertyName("userPrincipalName")] string? UserPrincipalName);

    private sealed record SolicitudRespuestaGraph(
        [property: JsonPropertyName("comment")] string Comment,
        [property: JsonPropertyName("message")] MensajeConAdjuntosGraph? Message = null);

    private sealed record MensajeConAdjuntosGraph(
        [property: JsonPropertyName("attachments"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<AdjuntoEnvioGraph>? Attachments,
        [property: JsonPropertyName("internetMessageHeaders"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<CabeceraGraph>? InternetMessageHeaders = null);

    private sealed record AdjuntoEnvioGraph(
        [property: JsonPropertyName("name")] string Name,
        [property: JsonPropertyName("contentType")] string ContentType,
        [property: JsonPropertyName("contentBytes")] string ContentBytes)
    {
        [JsonPropertyName("@odata.type")]
        public string ODataType => "#microsoft.graph.fileAttachment";
    }

    private sealed record RespuestaCrearMensajeGraph(
        [property: JsonPropertyName("id")] string? Id,
        [property: JsonPropertyName("conversationId")] string? ConversationId);

    private sealed record DireccionesDeMensajeGraph(
        [property: JsonPropertyName("from")] EmailAddressGraph? From,
        [property: JsonPropertyName("replyTo")] IReadOnlyList<EmailAddressGraph>? ReplyTo);

    private sealed record DestinatariosDeMensajeGraph(
        [property: JsonPropertyName("toRecipients")] IReadOnlyList<EmailAddressGraph> ToRecipients,
        [property: JsonPropertyName("ccRecipients")] IReadOnlyList<EmailAddressGraph> CcRecipients,
        [property: JsonPropertyName("bccRecipients")] IReadOnlyList<EmailAddressGraph> BccRecipients);

    private sealed record BorradorDeRespuestaGraph(
        [property: JsonPropertyName("toRecipients")] IReadOnlyList<EmailAddressGraph>? ToRecipients,
        [property: JsonPropertyName("ccRecipients")] IReadOnlyList<EmailAddressGraph>? CcRecipients,
        [property: JsonPropertyName("bccRecipients")] IReadOnlyList<EmailAddressGraph>? BccRecipients,
        [property: JsonPropertyName("internetMessageHeaders")] IReadOnlyList<CabeceraGraph>? InternetMessageHeaders);

    private sealed record MensajeNuevoGraph(
        [property: JsonPropertyName("subject")] string Subject,
        [property: JsonPropertyName("body")] CuerpoMensajeGraphConTipo Body,
        [property: JsonPropertyName("toRecipients")] IReadOnlyList<EmailAddressGraph> ToRecipients,
        [property: JsonPropertyName("attachments")] IReadOnlyList<AdjuntoEnvioGraph>? Attachments,
        [property: JsonPropertyName("ccRecipients"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<EmailAddressGraph>? CcRecipients = null,
        [property: JsonPropertyName("internetMessageHeaders"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<CabeceraGraph>? InternetMessageHeaders = null);

    /// <summary>sendMail exige "contentType" explícito en el body (a diferencia de /reply, que no lo pide) — de ahí este envoltorio en vez de reutilizar CuerpoMensajeGraph tal cual.</summary>
    private sealed record CuerpoMensajeGraphConTipo(
        [property: JsonPropertyName("contentType")] string ContentType,
        [property: JsonPropertyName("content")] string Content);

    private sealed record DireccionGraph([property: JsonPropertyName("address")] string? Address);

    private sealed record EmailAddressGraph([property: JsonPropertyName("emailAddress")] DireccionGraph? EmailAddress);

    private sealed record CuerpoMensajeGraph([property: JsonPropertyName("content")] string? Content);

    private sealed record AdjuntoDetalleGraph(
        [property: JsonPropertyName("id")] string? Id,
        [property: JsonPropertyName("name")] string? Name,
        [property: JsonPropertyName("contentType")] string? ContentType,
        [property: JsonPropertyName("size")] long? Size,
        [property: JsonPropertyName("isInline")] bool? IsInline,
        [property: JsonPropertyName("contentId")] string? ContentId);

    private sealed record CarpetaDetalleGraph(
        [property: JsonPropertyName("id")] string? Id,
        [property: JsonPropertyName("displayName")] string? DisplayName,
        [property: JsonPropertyName("parentFolderId")] string? ParentFolderId,
        [property: JsonPropertyName("unreadItemCount")] int? UnreadItemCount,
        [property: JsonPropertyName("totalItemCount")] int? TotalItemCount);

    private sealed record ListaCarpetasGraph([property: JsonPropertyName("value")] IReadOnlyList<CarpetaDetalleGraph>? Value);

    private sealed record MensajeResumenGraph(
        [property: JsonPropertyName("id")] string? Id,
        [property: JsonPropertyName("subject")] string? Subject,
        [property: JsonPropertyName("from")] EmailAddressGraph? From,
        [property: JsonPropertyName("receivedDateTime")] DateTime? ReceivedDateTime,
        [property: JsonPropertyName("conversationId")] string? ConversationId,
        [property: JsonPropertyName("hasAttachments")] bool? HasAttachments);

    private sealed record ListaMensajesResumenGraph([property: JsonPropertyName("value")] IReadOnlyList<MensajeResumenGraph>? Value);

    private sealed record MensajeDetalleGraph(
        [property: JsonPropertyName("subject")] string? Subject,
        [property: JsonPropertyName("from")] EmailAddressGraph? From,
        [property: JsonPropertyName("toRecipients")] IReadOnlyList<EmailAddressGraph>? ToRecipients,
        [property: JsonPropertyName("ccRecipients")] IReadOnlyList<EmailAddressGraph>? CcRecipients,
        [property: JsonPropertyName("body")] CuerpoMensajeGraph? Body,
        [property: JsonPropertyName("receivedDateTime")] DateTime? ReceivedDateTime,
        [property: JsonPropertyName("conversationId")] string? ConversationId,
        [property: JsonPropertyName("hasAttachments")] bool? HasAttachments,
        [property: JsonPropertyName("attachments")] IReadOnlyList<AdjuntoDetalleGraph>? Attachments,
        [property: JsonPropertyName("internetMessageHeaders")] IReadOnlyList<CabeceraGraph>? InternetMessageHeaders,
        [property: JsonPropertyName("replyTo")] IReadOnlyList<EmailAddressGraph>? ReplyTo = null);

    private sealed record CabeceraGraph(
        [property: JsonPropertyName("name")] string? Name,
        [property: JsonPropertyName("value")] string? Value);

    private sealed record SolicitudSuscripcionGraph(
        [property: JsonPropertyName("changeType")] string ChangeType,
        [property: JsonPropertyName("notificationUrl")] string NotificationUrl,
        [property: JsonPropertyName("resource")] string Resource,
        [property: JsonPropertyName("expirationDateTime")] DateTime ExpirationDateTime,
        [property: JsonPropertyName("clientState")] string ClientState);

    private sealed record SolicitudRenovacionGraph([property: JsonPropertyName("expirationDateTime")] DateTime ExpirationDateTime);

    private sealed record SuscripcionDetalleGraph(
        [property: JsonPropertyName("id")] string? Id,
        [property: JsonPropertyName("expirationDateTime")] DateTime? ExpirationDateTime);

    private sealed record RecursoNotificacionGraph([property: JsonPropertyName("id")] string? Id);

    private sealed record NotificacionGraph(
        [property: JsonPropertyName("resourceData")] RecursoNotificacionGraph? ResourceData,
        [property: JsonPropertyName("clientState")] string? ClientState,
        [property: JsonPropertyName("subscriptionId")] string? SubscriptionId);

    private sealed record NotificacionesGraph([property: JsonPropertyName("value")] IReadOnlyList<NotificacionGraph>? Value);
}
