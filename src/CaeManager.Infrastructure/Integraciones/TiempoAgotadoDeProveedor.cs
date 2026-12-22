using Polly.Timeout;

namespace CaeManager.Infrastructure.Integraciones;

/// <summary>
/// El filtro común de los <c>catch</c> de tiempo agotado de los clientes de Microsoft Graph y WhatsApp. Un plazo vence
/// de dos formas: el de la resiliencia HTTP lanza <see cref="TimeoutRejectedException"/> (que no es una
/// <see cref="OperationCanceledException"/>) y el del <see cref="HttpClient"/>, <see cref="TaskCanceledException"/>.
/// La cancelación pedida por quien llama no es un tiempo agotado y se sigue propagando.
/// </summary>
internal static class TiempoAgotadoDeProveedor
{
    internal static bool Es(Exception excepcion, CancellationToken cancellationToken) =>
        excepcion is TimeoutRejectedException or TaskCanceledException && !cancellationToken.IsCancellationRequested;
}
