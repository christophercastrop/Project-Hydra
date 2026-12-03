using Microsoft.AspNetCore.Http.Connections;

namespace CaeManager.Web.Services;

/// <summary>
/// Transporte de <c>/_blazor</c>: solo WebSocket, sin sondeo largo ni eventos enviados por el servidor (SSE). Decisión del
/// 2026-12-01 tras la PR #36: con los transportes de respaldo una pestaña ocupa dos peticiones que se abren y cierran
/// sin parar, y <see cref="LimitadorConexionesBlazor"/> no cuenta conexiones vivas sino peticiones sueltas; con WebSocket
/// cada conexión es una petición que dura lo que dura la conexión. Los navegadores que admite TALVEG tienen WebSocket; un
/// proxy que lo corte deja la aplicación sin interactividad en vez de degradarla a sondeo.
///
/// <para>
/// <b>Cómo.</b> Blazor mapea su hub dentro de <c>AddInteractiveServerRenderMode</c> con las opciones de conexión por
/// defecto y .NET 10 no expone cómo cambiarlas. La convención final de <c>MapRazorComponents</c> llega también a los
/// endpoints del hub, y el de negociación lleva como metadato la misma instancia de
/// <see cref="HttpConnectionDispatcherOptions"/> que el dispatcher lee en cada petición, tanto al negociar (qué transportes
/// anuncia) como al conectar (cuáles acepta). <c>TransporteBlazorSoloWebSocketTests</c> lo comprueba contra un servidor
/// real; que <c>Program.cs</c> la aplica lo vigila <c>ProteccionCircuitosBlazorEnProgramTests</c>.
/// </para>
/// </summary>
public static class TransporteBlazor
{
    public static void SoloWebSocket(EndpointBuilder endpoint)
    {
        foreach (var metadato in endpoint.Metadata)
        {
            if (metadato is HttpConnectionDispatcherOptions opciones)
                opciones.Transports = HttpTransportType.WebSockets;
        }
    }
}
