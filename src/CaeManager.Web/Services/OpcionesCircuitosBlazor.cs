using Microsoft.AspNetCore.Components.Server;
using Microsoft.AspNetCore.SignalR;

namespace CaeManager.Web.Services;

/// <summary>
/// Opciones nativas de los circuitos de Blazor Server y de su hub, que <c>Program.cs</c> aplica a
/// <c>AddInteractiveServerComponents</c> y a <c>AddHubOptions</c>. Viven aquí para que
/// <c>OpcionesCircuitosBlazorTests</c> fije los valores que llegan al contenedor: relajar uno exige tocar ese test.
/// El motivo de las cifras de circuito está en el comentario de <c>Program.cs</c> que precede a la llamada.
/// Acotan por proceso, no por Actor real: el reparto por usuario lo hace <see cref="LimitadorConexionesBlazor"/>.
/// </summary>
public static class OpcionesCircuitosBlazor
{
    /// <summary>32 KB, el valor por defecto de SignalR, fijado: cada mensaje de la conexión SignalR se almacena entero
    /// antes de procesarse. Los ficheros de <c>InputFile</c> viajan por streaming en trozos menores y no dependen de él.</summary>
    public const long TamanoMaximoMensajeRecibido = 32 * 1024;

    /// <summary>1, el valor por defecto, fijado: una conexión SignalR no ejecuta invocaciones del hub en paralelo.
    /// <see cref="FiltroUnCircuitoPorConexion"/> cuenta con ello para comprobar y marcar sin carrera.</summary>
    public const int InvocacionesParalelasPorCliente = 1;

    public static void ConfigurarCircuito(CircuitOptions opciones, IConfiguration configuracion)
    {
        opciones.DisconnectedCircuitMaxRetained =
            configuracion.GetValue("Circuit:DisconnectedCircuitMaxRetained", 50);
        opciones.DisconnectedCircuitRetentionPeriod = TimeSpan.FromMinutes(
            configuracion.GetValue("Circuit:DisconnectedCircuitRetentionMinutes", 3));
        opciones.PersistedCircuitInMemoryMaxRetained =
            configuracion.GetValue("Circuit:PersistedCircuitInMemoryMaxRetained", 100);
        opciones.MaxBufferedUnacknowledgedRenderBatches =
            configuracion.GetValue("Circuit:MaxBufferedUnacknowledgedRenderBatches", 10);
    }

    public static void ConfigurarHub(HubOptions opciones)
    {
        opciones.MaximumReceiveMessageSize = TamanoMaximoMensajeRecibido;
        opciones.MaximumParallelInvocationsPerClient = InvocacionesParalelasPorCliente;
        opciones.AddFilter(new FiltroUnCircuitoPorConexion());
    }
}
