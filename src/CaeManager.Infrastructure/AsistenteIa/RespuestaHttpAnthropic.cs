using System.Net.Http.Json;
using System.Text.Json;
using Polly;

namespace CaeManager.Infrastructure.AsistenteIa;

/// <summary>
/// El plazo por intento de cada cliente de Anthropic. Rige el intento en la resiliencia HTTP, que termina al llegar las
/// cabeceras, y también cuánto puede quedarse parado el cuerpo después.
/// </summary>
internal static class PlazosAnthropic
{
    internal static readonly TimeSpan SegundaOpinionCritica = TimeSpan.FromSeconds(60);
    internal static readonly TimeSpan IntencionCae = TimeSpan.FromSeconds(30);
    internal static readonly TimeSpan RedaccionRespuesta = TimeSpan.FromSeconds(30);

    /// <summary>Un paso del agente de la extensión: la persona lo está viendo y puede haber hasta tres intentos.</summary>
    internal static readonly TimeSpan AgenteExtension = TimeSpan.FromSeconds(20);
    internal static readonly TimeSpan Asistente = TimeSpan.FromSeconds(60);
    internal static readonly TimeSpan Trabajadores = TimeSpan.FromSeconds(120);
    internal static readonly TimeSpan VisitaCorreo = TimeSpan.FromSeconds(60);
    internal static readonly TimeSpan GestionCorreo = TimeSpan.FromSeconds(60);
    internal static readonly TimeSpan RelevanciaCae = TimeSpan.FromSeconds(60);
    internal static readonly TimeSpan DecisionesCerradas = TimeSpan.FromSeconds(30);
    internal static readonly TimeSpan Documentos = TimeSpan.FromSeconds(120);
}

/// <summary>Cómo falla una respuesta de Anthropic que no llega entera o no se puede leer.</summary>
internal static class RespuestaHttpAnthropic
{
    /// <summary>
    /// Plazo vencido (del cuerpo, de la resiliencia HTTP o de <see cref="HttpClient"/>) o petición que la resiliencia no
    /// dejó salir (circuito abierto). La cancelación pedida por quien llama no lo es y se sigue propagando.
    /// </summary>
    internal static bool EsTiempoAgotado(Exception excepcion, CancellationToken cancellationToken) =>
        excepcion is OperationCanceledException or ExecutionRejectedException && !cancellationToken.IsCancellationRequested;

    /// <summary>Como <c>ReadFromJsonAsync</c>, pero todo cuerpo ilegible sale como <see cref="JsonException"/>.</summary>
    internal static async Task<T?> LeerJsonAsync<T>(this HttpContent contenido, CancellationToken cancellationToken)
    {
        try
        {
            return await contenido.ReadFromJsonAsync<T>(cancellationToken);
        }
        // Un juego de caracteres que .NET no conoce no sale como JsonException.
        catch (InvalidOperationException ex)
        {
            throw new JsonException("La respuesta del proveedor no se puede leer.", ex);
        }
    }
}
