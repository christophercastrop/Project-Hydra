using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.Options;

namespace CaeManager.Web.Services;

/// <summary>
/// Limitador de <c>/_blazor</c>, encadenado al limitador global en <c>Program.cs</c> (OWASP ASVS 4.0.3 V11.1.4 y
/// API4:2023). Complementa a <see cref="LimiteCircuitosPorUsuarioHandler"/>, que cuenta circuitos pero solo puede
/// rechazarlos después de crearlos y deja abierta la conexión hasta que el navegador la suelta:
/// <list type="bullet">
/// <item>Conexiones nuevas por minuto (<see cref="OpcionesLimiteCircuitos.NegociacionesPorMinuto"/>): cada
/// <c>/_blazor/negotiate</c> y cada petición a <c>/_blazor</c> sin <c>id</c>, que es como un WebSocket se salta la
/// negociación.</item>
/// <item>Peticiones de transporte abiertas a la vez (<see cref="OpcionesLimiteCircuitos.ConexionesSimultaneas"/>):
/// el WebSocket ocupa su permiso mientras dura, porque el middleware lo suelta al terminar la petición; así un cliente
/// que ignore el rechazo del circuito no acumula conexiones.</item>
/// </list>
/// Reparte por usuario autenticado (el Actor real, <see cref="RegistroCircuitosPorUsuario.ClaveDelActorReal"/>) y, sin
/// sesión, por IP (<see cref="LimitadorApiPublica.IpDelCliente"/>). <c>/_blazor/disconnect</c> y
/// <c>/_blazor/initializers</c> no se limitan: el primero libera circuitos y el segundo es un JSON estático.
/// </summary>
public static class LimitadorConexionesBlazor
{
    private const string Ruta = "/_blazor";
    private const string RutaNegociacion = "/_blazor/negotiate";
    private static readonly TimeSpan IntervaloAviso = TimeSpan.FromSeconds(10);
    private static long _ultimoAvisoTicks;
    private static long _rechazosSinAvisar;

    public static PartitionedRateLimiter<HttpContext> Crear() =>
        PartitionedRateLimiter.CreateChained(
            PartitionedRateLimiter.Create<HttpContext, string>(ParticionConexionesNuevas),
            PartitionedRateLimiter.Create<HttpContext, string>(ParticionConexionesAbiertas));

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

    public static bool EsRutaBlazor(HttpContext contexto) => EsTransporte(contexto) || EsNegociacion(contexto);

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
                    EsNegociacion(http) ? "negociación" : "transporte",
                    RegistroCircuitosPorUsuario.ClaveDelActorReal(http.User) is null ? "IP" : "usuario");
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

    // El enrutado admite la barra final; sin quitarla, "/_blazor/" esquivaría el límite.
    private static string RutaNormalizada(HttpContext contexto) =>
        contexto.Request.Path.Value?.TrimEnd('/') ?? string.Empty;

    private static string Clave(HttpContext contexto) =>
        RegistroCircuitosPorUsuario.ClaveDelActorReal(contexto.User) is { } usuario
            ? $"usuario:{usuario}"
            : $"ip:{LimitadorApiPublica.IpDelCliente(contexto)}";

    private static OpcionesLimiteCircuitos Opciones(HttpContext contexto) =>
        contexto.RequestServices.GetService<IOptions<OpcionesLimiteCircuitos>>()?.Value ?? new OpcionesLimiteCircuitos();
}
