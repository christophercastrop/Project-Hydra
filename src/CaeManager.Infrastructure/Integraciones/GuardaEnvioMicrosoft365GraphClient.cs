using CaeManager.Application.Integraciones;
using CaeManager.Domain.Common;
using CaeManager.Infrastructure.Email;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace CaeManager.Infrastructure.Integraciones;

/// <summary>
/// Guarda de envío delante de <see cref="Microsoft365GraphClient"/> (ver <see cref="EnvioCorreoOptions"/>).
/// Solo comprueba los dos métodos que sacan correo del buzón; ingesta, tokens y suscripciones se
/// delegan siempre, porque cerrar la salida no puede dejar a la Conexión sin entrada ni sin renovar.
///
/// <para>
/// Que una respuesta vaya de verdad a su <see cref="DestinoRespuesta"/> lo comprueba el cliente, después de esta guarda. Por
/// eso <see cref="ModoEnvioCorreo.SoloPermitidos"/> no la deja salir y solo sale con la guarda abierta.
/// </para>
/// </summary>
public sealed class GuardaEnvioMicrosoft365GraphClient(
    IMicrosoft365GraphClient interno,
    IOptions<EnvioCorreoOptions> opciones,
    ILogger<GuardaEnvioMicrosoft365GraphClient> logger) : IMicrosoft365GraphClient
{
    public Task<Result<string?>> EnviarRespuestaAsync(
        string accessToken, BuzonGraph buzon, string mensajeExternoIdOrigen, DestinoRespuesta destino, string cuerpoHtml,
        IReadOnlyList<AdjuntoParaEnviarDto>? adjuntos, CancellationToken cancellationToken, bool contenidoIaRevisada = false,
        Func<CancellationToken, Task<bool>>? puertaAntesDeEnviar = null)
    {
        var config = opciones.Value;

        if (config.PermiteEnvioA([]))
            return interno.EnviarRespuestaAsync(
                accessToken, buzon, mensajeExternoIdOrigen, destino, cuerpoHtml, adjuntos, cancellationToken, contenidoIaRevisada,
                puertaAntesDeEnviar);

        AnotarBloqueo(config, "respuesta");
        return Task.FromResult(Result.Fallo<string?>(config.ErrorEnvioCerrado()));
    }

    public Task<Result<MensajeEnviadoGraphDto>> EnviarNuevoMensajeAsync(
        string accessToken, BuzonGraph buzon, IReadOnlyList<string> destinatarios, string asunto, string cuerpoHtml,
        IReadOnlyList<AdjuntoParaEnviarDto>? adjuntos, Func<CancellationToken, Task<bool>> puertaAntesDeEnviar,
        CancellationToken cancellationToken, IReadOnlyList<string>? copia = null, bool contenidoIaRevisada = false)
    {
        var config = opciones.Value;

        if (config.PermiteEnvioA([.. destinatarios, .. copia ?? []]))
            return interno.EnviarNuevoMensajeAsync(
                accessToken, buzon, destinatarios, asunto, cuerpoHtml, adjuntos, puertaAntesDeEnviar, cancellationToken, copia,
                contenidoIaRevisada);

        AnotarBloqueo(config, "mensaje nuevo");
        return Task.FromResult(Result.Fallo<MensajeEnviadoGraphDto>(config.ErrorEnvioCerrado()));
    }

    private void AnotarBloqueo(EnvioCorreoOptions config, string envio) =>
        logger.LogWarning(EnvioCorreoOptions.TextoBloqueo + ": canal Microsoft 365, {Envio}, modo {Modo}.", envio, config.ModoEfectivo);

    public string ConstruirUrlAutorizacion(string redirectUri, string state) =>
        interno.ConstruirUrlAutorizacion(redirectUri, state);

    public Task<Result<TokensGraphDto>> IntercambiarCodigoPorTokensAsync(string code, string redirectUri, CancellationToken cancellationToken) =>
        interno.IntercambiarCodigoPorTokensAsync(code, redirectUri, cancellationToken);

    public Task<Result<TokensGraphDto>> RefrescarTokensAsync(string refreshToken, CancellationToken cancellationToken) =>
        interno.RefrescarTokensAsync(refreshToken, cancellationToken);

    public Task<Result<TokenAplicacionGraphDto>> ObtenerTokenAplicacionAsync(string directorioId, CancellationToken cancellationToken) =>
        interno.ObtenerTokenAplicacionAsync(directorioId, cancellationToken);

    public Task<Result<string>> ObtenerBuzonEmailAsync(string accessToken, CancellationToken cancellationToken) =>
        interno.ObtenerBuzonEmailAsync(accessToken, cancellationToken);

    public Task<Result<string>> ObtenerIdentidadBuzonAsync(string accessToken, BuzonGraph buzon, CancellationToken cancellationToken) =>
        interno.ObtenerIdentidadBuzonAsync(accessToken, buzon, cancellationToken);

    public Task<Result<MensajeGraphDto>> ObtenerMensajeAsync(
        string accessToken, BuzonGraph buzon, string mensajeId, CancellationToken cancellationToken) =>
        interno.ObtenerMensajeAsync(accessToken, buzon, mensajeId, cancellationToken);

    public Task<Result<byte[]>> ObtenerContenidoAdjuntoAsync(
        string accessToken, BuzonGraph buzon, string mensajeId, string adjuntoExternoId, CancellationToken cancellationToken) =>
        interno.ObtenerContenidoAdjuntoAsync(accessToken, buzon, mensajeId, adjuntoExternoId, cancellationToken);

    public Task<Result<IReadOnlyList<CarpetaGraphDto>>> ListarCarpetasAsync(
        string accessToken, BuzonGraph buzon, Func<CancellationToken, Task<bool>> puertaEntrePeticiones, CancellationToken cancellationToken) =>
        interno.ListarCarpetasAsync(accessToken, buzon, puertaEntrePeticiones, cancellationToken);

    public Task<Result<IReadOnlyList<MensajeResumenGraphDto>>> ListarMensajesAsync(
        string accessToken, BuzonGraph buzon, string carpetaExternoId, int top, int skip, CancellationToken cancellationToken) =>
        interno.ListarMensajesAsync(accessToken, buzon, carpetaExternoId, top, skip, cancellationToken);

    public Task<Result<SuscripcionGraphDto>> CrearSuscripcionAsync(
        string accessToken, BuzonGraph buzon, string notificationUrl, string clientState, CancellationToken cancellationToken) =>
        interno.CrearSuscripcionAsync(accessToken, buzon, notificationUrl, clientState, cancellationToken);

    public Task<Result<SuscripcionGraphDto>> RenovarSuscripcionAsync(string accessToken, string graphSubscriptionId, CancellationToken cancellationToken) =>
        interno.RenovarSuscripcionAsync(accessToken, graphSubscriptionId, cancellationToken);

    public string? UrlNotificacion(Guid conexionId) => interno.UrlNotificacion(conexionId);

    public Task<Result> EliminarSuscripcionAsync(string accessToken, string graphSubscriptionId, CancellationToken cancellationToken) =>
        interno.EliminarSuscripcionAsync(accessToken, graphSubscriptionId, cancellationToken);

    public Task<Result<PaginaMensajesRecibidosGraphDto>> ListarRecibidosDesdeAsync(
        string accessToken, BuzonGraph buzon, DateTime desdeUtc, CancellationToken cancellationToken) =>
        interno.ListarRecibidosDesdeAsync(accessToken, buzon, desdeUtc, cancellationToken);

    public Task<Result<PaginaMensajesRecibidosGraphDto>> ListarRecibidosEnSegundoAsync(
        string accessToken, BuzonGraph buzon, DateTime segundoUtc, string? despuesDeId, CancellationToken cancellationToken) =>
        interno.ListarRecibidosEnSegundoAsync(accessToken, buzon, segundoUtc, despuesDeId, cancellationToken);

    public string ConstruirPayloadRecuperacion(IReadOnlyList<string> mensajeIds) =>
        interno.ConstruirPayloadRecuperacion(mensajeIds);

    public IReadOnlyList<string?> ExtraerMensajeIdsDeNotificacion(string payloadJson) =>
        interno.ExtraerMensajeIdsDeNotificacion(payloadJson);

    public string? ExtraerClientStateDeNotificacion(string payloadJson) =>
        interno.ExtraerClientStateDeNotificacion(payloadJson);

    public string? ExtraerSubscriptionIdDeNotificacion(string payloadJson) =>
        interno.ExtraerSubscriptionIdDeNotificacion(payloadJson);
}
