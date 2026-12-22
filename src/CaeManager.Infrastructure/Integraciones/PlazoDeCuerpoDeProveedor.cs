using Polly.Timeout;

namespace CaeManager.Infrastructure.Integraciones;

/// <summary>
/// El plazo para leer el cuerpo de una respuesta de Microsoft Graph, de Meta o de Anthropic. El de la resiliencia HTTP
/// termina al llegar las cabeceras y el de <see cref="HttpClient"/> es infinito en esos clientes, así que sin este un cuerpo
/// que deja de llegar no termina nunca. Al vencer lanza <see cref="TimeoutRejectedException"/>, que recogen los mismos
/// <c>catch</c> que los demás tiempos agotados (<see cref="TiempoAgotadoDeProveedor"/>); si la conexión se corta,
/// <see cref="HttpRequestException"/>. No reintenta nada.
/// </summary>
internal static class PlazoDeCuerpoDeProveedor
{
    /// <summary>El mismo valor que el plazo por intento de Graph y Meta; quien tiene otro lo pasa en la llamada.</summary>
    private static readonly TimeSpan Plazo = TimeSpan.FromSeconds(30);

    /// <summary>El cuerpo de un error solo aporta diagnóstico: uno mayor se descarta.</summary>
    private const long MaximoBytesDeError = 1024 * 1024;

    /// <summary>
    /// Envía y deja el cuerpo entero en memoria. Con <paramref name="leerCuerpoDeExito"/> en false, el de una respuesta
    /// correcta queda sin leer: quien no lo necesita decide con el estado, y quien sí, lo lee con
    /// <see cref="LeerConPlazoAsync"/>. Una respuesta de error conserva siempre su estado y sus cabeceras, aunque su
    /// cuerpo no llegue.
    /// </summary>
    internal static async Task<HttpResponseMessage> EnviarConPlazoDeCuerpoAsync(
        this HttpClient cliente,
        HttpRequestMessage peticion,
        TimeProvider reloj,
        CancellationToken cancellationToken,
        bool leerCuerpoDeExito = true,
        TimeSpan? plazo = null)
    {
        var respuesta = await cliente.SendAsync(peticion, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        if (respuesta.IsSuccessStatusCode && !leerCuerpoDeExito)
            return respuesta;

        try
        {
            var cuerpo = respuesta.IsSuccessStatusCode
                ? await respuesta.Content.LeerConPlazoAsync(cliente.MaxResponseContentBufferSize, reloj, cancellationToken, plazo)
                    ?? throw new HttpRequestException("El cuerpo de la respuesta del proveedor supera el máximo admitido.")
                : await LeerCuerpoDeErrorAsync(respuesta.Content, reloj, cancellationToken, plazo);
            SustituirCuerpo(respuesta, cuerpo);
            return respuesta;
        }
        catch
        {
            respuesta.Dispose();
            throw;
        }
    }

    private static async Task<byte[]> LeerCuerpoDeErrorAsync(
        HttpContent contenido, TimeProvider reloj, CancellationToken cancellationToken, TimeSpan? plazo)
    {
        try
        {
            return await contenido.LeerConPlazoAsync(MaximoBytesDeError, reloj, cancellationToken, plazo) ?? [];
        }
        // Una cancelación que no pidió quien llama tampoco borra el rechazo, que ya está en el estado.
        catch (Exception ex) when (ex is TimeoutRejectedException or HttpRequestException
                                   || ex is OperationCanceledException && !cancellationToken.IsCancellationRequested)
        {
            return [];
        }
    }

    private static void SustituirCuerpo(HttpResponseMessage respuesta, byte[] cuerpo)
    {
        var original = respuesta.Content;
        var leido = new ByteArrayContent(cuerpo);
        foreach (var (nombre, valores) in original.Headers)
        {
            // La longitud la calcula el contenido nuevo. De un error solo se leen códigos ASCII: sin el tipo, un juego de
            // caracteres que .NET no conoce, aunque venga repetido, no impide leerlos.
            if (!string.Equals(nombre, "Content-Length", StringComparison.OrdinalIgnoreCase)
                && (respuesta.IsSuccessStatusCode || !string.Equals(nombre, "Content-Type", StringComparison.OrdinalIgnoreCase)))
                leido.Headers.TryAddWithoutValidation(nombre, valores);
        }

        respuesta.Content = leido;
        original.Dispose();
    }

    /// <summary>
    /// Copia el cuerpo sin pasar de <paramref name="maximoBytes"/>; devuelve null si lo supera. El plazo vuelve a
    /// empezar con cada fragmento: corta una lectura parada, no una lenta.
    /// </summary>
    internal static Task<byte[]?> LeerConPlazoAsync(
        this HttpContent contenido, long maximoBytes, TimeProvider reloj, CancellationToken cancellationToken,
        TimeSpan? plazo = null) =>
        ConPlazoAsync<byte[]?>(
            async (token, renovarPlazo) =>
            {
                await using var flujo = await contenido.ReadAsStreamAsync(token);
                using var destino = new MemoryStream();
                var lote = new byte[81920];
                int leidos;
                while ((leidos = await flujo.ReadAsync(lote, token)) > 0)
                {
                    if (destino.Length + leidos > maximoBytes)
                        return null;

                    destino.Write(lote, 0, leidos);
                    renovarPlazo();
                }

                return destino.ToArray();
            },
            reloj,
            plazo ?? Plazo,
            cancellationToken);

    private static async Task<T> ConPlazoAsync<T>(
        Func<CancellationToken, Action, Task<T>> leer, TimeProvider reloj, TimeSpan espera,
        CancellationToken cancellationToken)
    {
        using var plazo = new CancellationTokenSource(espera, reloj);
        using var enlazado = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, plazo.Token);
        try
        {
            return await leer(enlazado.Token, () => plazo.CancelAfter(espera));
        }
        // Al cortar la lectura, el transporte puede avisar con otra excepción (la conexión cerrada, por ejemplo).
        catch (Exception ex) when (plazo.IsCancellationRequested || cancellationToken.IsCancellationRequested)
        {
            // La cancelación de quien llama manda: nunca se presenta como tiempo agotado.
            cancellationToken.ThrowIfCancellationRequested();
            throw new TimeoutRejectedException("El cuerpo de la respuesta del proveedor dejó de llegar.", ex);
        }
        // Leído como flujo, un corte de la conexión no llega como HttpRequestException, que es lo que esperan los clientes.
        catch (IOException ex)
        {
            throw new HttpRequestException("La conexión se cortó antes de recibir el cuerpo entero.", ex);
        }
    }
}
