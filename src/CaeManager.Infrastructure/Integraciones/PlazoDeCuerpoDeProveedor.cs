using Polly.Timeout;

namespace CaeManager.Infrastructure.Integraciones;

/// <summary>
/// El plazo para leer el cuerpo de una respuesta de Microsoft Graph o de Meta. El de la resiliencia HTTP termina al
/// llegar las cabeceras y el de <see cref="HttpClient"/> es infinito en estos dos clientes, así que sin este un cuerpo
/// que deja de llegar no termina nunca. Al vencer lanza <see cref="TimeoutRejectedException"/>, que recogen los mismos
/// <c>catch</c> que los demás tiempos agotados (<see cref="TiempoAgotadoDeProveedor"/>). No reintenta nada.
/// </summary>
internal static class PlazoDeCuerpoDeProveedor
{
    /// <summary>El mismo valor que el plazo por intento configurado para estas llamadas.</summary>
    private static readonly TimeSpan Plazo = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Envía y, salvo con <see cref="HttpCompletionOption.ResponseHeadersRead"/>, deja el cuerpo entero en memoria
    /// dentro del plazo. Con esa opción el cuerpo queda sin leer: se lee con <see cref="LeerAdjuntoAsync"/>.
    /// </summary>
    internal static async Task<HttpResponseMessage> EnviarConPlazoDeCuerpoAsync(
        this HttpClient cliente,
        HttpRequestMessage peticion,
        TimeProvider reloj,
        CancellationToken cancellationToken,
        HttpCompletionOption fin = HttpCompletionOption.ResponseContentRead)
    {
        var respuesta = await cliente.SendAsync(peticion, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        if (fin == HttpCompletionOption.ResponseHeadersRead)
            return respuesta;

        try
        {
            await ConPlazoAsync(
                async (token, _) =>
                {
                    await respuesta.Content.LoadIntoBufferAsync(token);
                    return true;
                },
                reloj,
                cancellationToken);
            return respuesta;
        }
        catch
        {
            respuesta.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Copia el cuerpo sin pasar de <paramref name="maximoBytes"/>; devuelve null si lo supera. El plazo vuelve a
    /// empezar con cada fragmento: corta una descarga parada, no una lenta.
    /// </summary>
    internal static Task<byte[]?> LeerAdjuntoAsync(
        this HttpContent contenido, long maximoBytes, TimeProvider reloj, CancellationToken cancellationToken) =>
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
            cancellationToken);

    private static async Task<T> ConPlazoAsync<T>(
        Func<CancellationToken, Action, Task<T>> leer, TimeProvider reloj, CancellationToken cancellationToken)
    {
        using var plazo = new CancellationTokenSource(Plazo, reloj);
        using var enlazado = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, plazo.Token);
        try
        {
            return await leer(enlazado.Token, () => plazo.CancelAfter(Plazo));
        }
        // Al cortar la lectura, el transporte puede avisar con otra excepción (la conexión cerrada, por ejemplo).
        catch (Exception ex) when (plazo.IsCancellationRequested || cancellationToken.IsCancellationRequested)
        {
            // La cancelación de quien llama manda: nunca se presenta como tiempo agotado.
            cancellationToken.ThrowIfCancellationRequested();
            throw new TimeoutRejectedException("El cuerpo de la respuesta del proveedor dejó de llegar.", ex);
        }
    }
}
