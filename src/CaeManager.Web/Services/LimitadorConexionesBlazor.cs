using System.Security.Claims;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.Options;

namespace CaeManager.Web.Services;

/// <summary>
/// Cupos del limitador de <c>/_blazor</c> (sección <c>RateLimiting:Blazor</c>; OWASP ASVS 4.0.3 V11.1.4 y API4:2023).
///
/// <para>
/// <b>Por qué estas cifras.</b> No hay una decisión de producto sobre cuántas pestañas abre una persona; son valores
/// técnicos prudentes y configurables. Veinte conexiones simultáneas son veinte pestañas en régimen estable:
/// <c>/_blazor</c> solo admite WebSocket (<see cref="TransporteBlazor"/>), una petición viva por conexión. Tras un corte
/// de red el margen real es de unas diez: el servidor conserva los WebSocket huérfanos hasta que vence el tiempo de espera
/// del cliente, y cada pestaña que reconecta ocupa otro permiso mientras tanto. La cifra se fijó cuando aún se admitían
/// los transportes de respaldo (sondeo largo, SSE), con dos peticiones por pestaña, y se mantiene sin decisión nueva. Sesenta
/// conexiones nuevas por minuto absorben la reconexión de diez pestañas tras un corte de red, con reintentos. Sesenta
/// desconexiones por minuto son una por cada conexión nueva que el cupo anterior admite: cerrar una pestaña envía una.
/// </para>
/// </summary>
public sealed class OpcionesLimitadorBlazor
{
    public const string Seccion = "RateLimiting:Blazor";

    /// <summary>Peticiones de transporte de <c>/_blazor</c> abiertas a la vez por usuario, o por IP si no hay sesión.</summary>
    public int ConexionesSimultaneas { get; set; } = 20;

    /// <summary>Conexiones nuevas (negociación o WebSocket sin negociar) por minuto, por usuario o por IP.</summary>
    public int NegociacionesPorMinuto { get; set; } = 60;

    /// <summary><c>POST /_blazor/disconnect</c> por minuto, por usuario o por IP.</summary>
    public int DesconexionesPorMinuto { get; set; } = 60;

    public bool SonValidas() => ConexionesSimultaneas > 0 && NegociacionesPorMinuto > 0 && DesconexionesPorMinuto > 0;
}

/// <summary>
/// Limitador de <c>/_blazor</c>, encadenado al limitador global en <c>Program.cs</c> detrás de <c>UseAuthentication</c>
/// (OWASP ASVS 4.0.3 V11.1.4 y API4:2023):
/// <list type="bullet">
/// <item>Conexiones nuevas por minuto (<see cref="OpcionesLimitadorBlazor.NegociacionesPorMinuto"/>): cada
/// <c>/_blazor/negotiate</c> y cada petición a <c>/_blazor</c> sin <c>id</c>, que es como un WebSocket se salta la
/// negociación.</item>
/// <item>Peticiones de transporte abiertas a la vez (<see cref="OpcionesLimitadorBlazor.ConexionesSimultaneas"/>):
/// el WebSocket ocupa su permiso mientras dura, porque el middleware lo suelta al terminar la petición.</item>
/// <item>Desconexiones por minuto (<see cref="OpcionesLimitadorBlazor.DesconexionesPorMinuto"/>): cada
/// <c>/_blazor/disconnect</c> descifra el identificador del circuito que recibe; sin cupo, una ráfaga anónima lo
/// convertía en trabajo de CPU gratuito. Rechazarla solo deja el circuito retenido hasta que caduque.</item>
/// </list>
/// Reparte por usuario autenticado (el Actor real, <see cref="ClaveDelActorReal"/>) y, sin sesión, por IP
/// (<see cref="LimitadorApiPublica.IpDelCliente"/>). <c>/_blazor/initializers</c> no se limita: es un JSON estático.
/// Las rutas se comparan sin mayúsculas y sin barra final, igual que las enruta el framework.
/// </summary>
public static class LimitadorConexionesBlazor
{
    private const string Ruta = "/_blazor";
    private const string RutaNegociacion = "/_blazor/negotiate";
    private const string RutaDesconexion = "/_blazor/disconnect";
    private static readonly TimeSpan IntervaloAviso = TimeSpan.FromSeconds(10);
    private static long _ultimoAvisoTicks;
    private static long _rechazosSinAvisar;

    public static PartitionedRateLimiter<HttpContext> Crear() =>
        PartitionedRateLimiter.CreateChained(
            PartitionedRateLimiter.Create<HttpContext, string>(ParticionConexionesNuevas),
            PartitionedRateLimiter.Create<HttpContext, string>(ParticionConexionesAbiertas),
            PartitionedRateLimiter.Create<HttpContext, string>(ParticionDesconexiones));

    public static RateLimitPartition<string> ParticionConexionesNuevas(HttpContext contexto)
    {
        if (!EsConexionNueva(contexto))
            return RateLimitPartition.GetNoLimiter("blazor-sin-limite");

        var permisos = Opciones(contexto).NegociacionesPorMinuto;
        return RateLimitPartition.GetFixedWindowLimiter($"blazor-nuevas:{permisos}:{Clave(contexto)}", _ =>
            new FixedWindowRateLimiterOptions { PermitLimit = permisos, Window = TimeSpan.FromMinutes(1), QueueLimit = 0 });
    }

    public static RateLimitPartition<string> ParticionConexionesAbiertas(HttpContext contexto)
    {
        if (!EsTransporte(contexto))
            return RateLimitPartition.GetNoLimiter("blazor-sin-limite");

        var permisos = Opciones(contexto).ConexionesSimultaneas;
        return RateLimitPartition.GetConcurrencyLimiter($"blazor-abiertas:{permisos}:{Clave(contexto)}", _ =>
            new ConcurrencyLimiterOptions { PermitLimit = permisos, QueueLimit = 0 });
    }

    public static RateLimitPartition<string> ParticionDesconexiones(HttpContext contexto)
    {
        if (!EsDesconexion(contexto))
            return RateLimitPartition.GetNoLimiter("blazor-sin-limite");

        var permisos = Opciones(contexto).DesconexionesPorMinuto;
        return RateLimitPartition.GetFixedWindowLimiter($"blazor-desconexiones:{permisos}:{Clave(contexto)}", _ =>
            new FixedWindowRateLimiterOptions { PermitLimit = permisos, Window = TimeSpan.FromMinutes(1), QueueLimit = 0 });
    }

    public static bool EsRutaBlazor(HttpContext contexto) =>
        EsTransporte(contexto) || EsNegociacion(contexto) || EsDesconexion(contexto);

    /// <summary>
    /// Clave del limitador: el Id del usuario autenticado, que es siempre el Actor real. El Workspace operativo
    /// derivado, la Sesión Privilegiada o el Tenant seleccionado viajan en otras coordenadas y no cambian la persona que
    /// conecta, así que no abren cupos nuevos. Sin sesión, <c>null</c>: el cupo es el de la IP.
    /// </summary>
    public static string? ClaveDelActorReal(ClaimsPrincipal? principal) =>
        principal?.Identity?.IsAuthenticated == true
        && Guid.TryParse(principal.FindFirst(ClaimTypes.NameIdentifier)?.Value, out var id)
        && id != Guid.Empty
            ? id.ToString("N")
            : null;

    /// <summary>
    /// Rechazo de <c>/_blazor</c>, llamado desde el <c>OnRejected</c> global: apaga las páginas de estado, que
    /// reejecutarían el 429 hacia <c>/not-found</c> y pintarían una página entera por cada rechazo, y deja un aviso sin
    /// Id de usuario ni IP, a lo sumo cada diez segundos con los rechazos acumulados, para que una ráfaga no inunde el log.
    /// </summary>
    public static ValueTask RechazarAsync(OnRejectedContext contexto)
    {
        var http = contexto.HttpContext;
        if (http.Features.Get<IStatusCodePagesFeature>() is { } paginasEstado)
            paginasEstado.Enabled = false;

        Interlocked.Increment(ref _rechazosSinAvisar);
        var ahora = DateTime.UtcNow.Ticks;
        var ultimo = Interlocked.Read(ref _ultimoAvisoTicks);
        if (ahora - ultimo >= IntervaloAviso.Ticks
            && Interlocked.CompareExchange(ref _ultimoAvisoTicks, ahora, ultimo) == ultimo)
        {
            var rechazos = Interlocked.Exchange(ref _rechazosSinAvisar, 0);
            http.RequestServices.GetService<ILoggerFactory>()?.CreateLogger(typeof(LimitadorConexionesBlazor).FullName!)
                .LogWarning(
                    "Conexiones de Blazor rechazadas por el limitador de /_blazor: {Rechazos} desde el aviso anterior (última: {Tipo}, partición por {Alcance})",
                    rechazos,
                    EsNegociacion(http) ? "negociación" : EsDesconexion(http) ? "desconexión" : "transporte",
                    ClaveDelActorReal(http.User) is null ? "IP" : "usuario");
        }

        return ValueTask.CompletedTask;
    }

    // Sin "id" (o con "id" vacío, que SignalR trata igual) solo hay dos casos: un WebSocket que se salta la negociación
    // o una petición que SignalR rechaza con 400. No se mira si es WebSocket: el middleware de WebSockets va dentro del
    // endpoint de SignalR, detrás del limitador, y aquí todavía no ha marcado la petición.
    private static bool EsConexionNueva(HttpContext contexto) =>
        EsNegociacion(contexto) || (EsTransporte(contexto) && string.IsNullOrEmpty(contexto.Request.Query["id"]));

    private static bool EsNegociacion(HttpContext contexto) => RutaNormalizada(contexto).Equals(RutaNegociacion, StringComparison.OrdinalIgnoreCase);

    private static bool EsTransporte(HttpContext contexto) => RutaNormalizada(contexto).Equals(Ruta, StringComparison.OrdinalIgnoreCase);

    private static bool EsDesconexion(HttpContext contexto) => RutaNormalizada(contexto).Equals(RutaDesconexion, StringComparison.OrdinalIgnoreCase);

    // El enrutado admite la barra final; sin quitarla, "/_blazor/" esquivaría el límite.
    private static string RutaNormalizada(HttpContext contexto) =>
        contexto.Request.Path.Value?.TrimEnd('/') ?? string.Empty;

    private static string Clave(HttpContext contexto) =>
        ClaveDelActorReal(contexto.User) is { } usuario
            ? $"usuario:{usuario}"
            : $"ip:{LimitadorApiPublica.IpDelCliente(contexto)}";

    private static OpcionesLimitadorBlazor Opciones(HttpContext contexto) =>
        contexto.RequestServices.GetService<IOptions<OpcionesLimitadorBlazor>>()?.Value ?? new OpcionesLimitadorBlazor();
}
