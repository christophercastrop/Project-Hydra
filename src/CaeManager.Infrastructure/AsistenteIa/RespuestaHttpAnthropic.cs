using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using CaeManager.Application.DocumentosIa;
using Polly;
using Polly.CircuitBreaker;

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

    /// <summary>
    /// Fin del código de error de una respuesta HTTP fallida. Solo un rechazo de la petición dice que no se procesó; un 5xx o un
    /// 408 pueden llegar con el trabajo hecho (ver <see cref="ReintentoProveedorIa"/>).
    /// </summary>
    internal static string SufijoDeError(HttpStatusCode estado) => estado is
        HttpStatusCode.BadRequest or HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or HttpStatusCode.NotFound
        or HttpStatusCode.RequestEntityTooLarge or HttpStatusCode.TooManyRequests
            ? FallosIaSinCobro.SufijoNoProcesada
            : ".ErrorApi";

    /// <summary>Lo mismo para <see cref="EsTiempoAgotado"/>: con el circuito abierto, la petición no llegó a salir.</summary>
    internal static string SufijoDeError(Exception excepcion) =>
        excepcion is BrokenCircuitException ? FallosIaSinCobro.SufijoNoProcesada : ".TiempoAgotado";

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
