using System.Text;
using CaeManager.Application.Common;
using CaeManager.Application.Integraciones;
using CaeManager.Domain.Integraciones;
using CaeManager.Infrastructure.Autenticacion;

namespace CaeManager.Web.Api.Integraciones;

/// <summary>
/// Webhook de notificaciones de Microsoft Graph (P3-33). Sin autenticación
/// de ASP.NET Core Identity — Graph no manda cookie ni ApiKey; la confianza
/// se resuelve por el Id de <see cref="ConexionIntegracion"/> en la propia
/// URL más el <c>clientState</c> que Graph devuelve sin cambios en cada
/// notificación (Project-Hydra-Negocio/tecnico/docs/MULTITENANCY.md § 8, tercer modo de resolución de
/// Tenant propietario — ver <see cref="IWebhookTenantResolver"/>). La notificación debe
/// ser JSON en UTF-8 y aportar un <c>clientState</c> antes de invocar el resolver.
///
/// POST atiende la validación de Graph al crear la suscripción y las
/// notificaciones reales — solo persiste <see cref="EventoWebhook"/> y
/// responde, nunca llama a Graph de forma síncrona dentro del request
/// entrante (Project-Hydra-Negocio/tecnico/ARQUITECTURA-INTEGRACIONES.md § 6.4) —
/// <c>IngestaWebhookHostedService</c> (Infrastructure) hace el trabajo real
/// fuera de este ciclo de petición/respuesta.
///
/// Deduplicación de notificaciones (auditoría módulo 6, decisión explícita):
/// Graph no expone en el payload ningún identificador de entrega único y
/// estable — solo <c>resourceData.id</c> (el Id del propio mensaje),
/// <c>clientState</c> y <c>subscriptionId</c> (ver
/// <c>Microsoft365GraphClient.NotificacionGraph</c>), los tres reutilizables
/// entre reintentos legítimos de la misma notificación, así que no hay nada
/// propio del "envío" que deduplicar aquí. No hace falta: cada notificación
/// vuelve a pedir el mensaje a Graph por su Id y
/// <c>IngestaWebhookService.IngerirMensajeAsync</c> ya descarta sin efecto
/// cualquier mensaje cuyo <c>MensajeExternoId</c> (el Id inmutable de Graph)
/// ya esté persistido — una notificación repetida para el mismo mensaje es
/// un no-op, con o sin tabla de deduplicación de notificaciones crudas.
/// </summary>
public static class WebhookMicrosoft365Endpoints
{
    private const int MaximoCaracteresToken = 1024;
    private static readonly UTF8Encoding Utf8Estricto = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    public static IEndpointRouteBuilder MapWebhookMicrosoft365Endpoints(this IEndpointRouteBuilder endpoints)
    {
        // P41c: el llamador es un sistema de un tercero, no una persona, y este
        // endpoint es anónimo —no hay identidad de sesión que lo delate—. El
        // filtro va en el GRUPO para que ningún endpoint nuevo lo olvide; sin
        // él, cada escritura de aquí se auditaba como `Desconocido`.
        var grupo = endpoints.MapGroup("/api/integraciones/webhooks/microsoft365")
            .AllowAnonymous()
            .AddEndpointFilter<ActorIntegracionExternaEndpointFilter>();

        grupo.MapGet("/{conexionId:guid}", (HttpRequest request) => ResponderValidacion(request));

        grupo.MapPost("/{conexionId:guid}", async (
            Guid conexionId, HttpRequest request,
            IMicrosoft365GraphClient graphClient, IWebhookTenantResolver tenantResolver,
            IEventoWebhookRepository eventoRepositorio, IUnitOfWork unitOfWork,
            ILogger<Program> logger, CancellationToken cancellationToken) =>
        {
            if (request.Query.ContainsKey("validationToken"))
                return ResponderValidacion(request);

            var cuerpo = await LimiteCuerpoWebhook.LeerAsync(request, cancellationToken);
            if (cuerpo is null)
            {
                logger.LogWarning(
                    "Notificación de webhook de Microsoft 365 rechazada para la conexión {ConexionId}: cuerpo mayor de {Maximo} bytes.",
                    conexionId, LimiteCuerpoWebhook.MaximoBytes);
                return Results.StatusCode(StatusCodes.Status413PayloadTooLarge);
            }

            string payload;
            try
            {
                payload = Utf8Estricto.GetString(cuerpo);
            }
            catch (DecoderFallbackException)
            {
                logger.LogWarning(
                    "Notificación de webhook de Microsoft 365 rechazada para la conexión {ConexionId}: UTF-8 inválido.", conexionId);
                return Results.Unauthorized();
            }

            var clientStateRecibido = graphClient.ExtraerClientStateDeNotificacion(payload);
            if (string.IsNullOrWhiteSpace(clientStateRecibido))
            {
                logger.LogWarning(
                    "Notificación de webhook de Microsoft 365 rechazada para la conexión {ConexionId}: sin clientState o lote heterogéneo.", conexionId);
                return Results.Unauthorized();
            }

            var subscriptionIdRecibido = graphClient.ExtraerSubscriptionIdDeNotificacion(payload);

            var verificacion = await tenantResolver.VerificarAsync(conexionId, clientStateRecibido, subscriptionIdRecibido, cancellationToken);
            if (!verificacion.Verificado)
            {
                logger.LogWarning(
                    "Notificación de webhook de Microsoft 365 rechazada para la conexión {ConexionId}: clientState o subscriptionId no coinciden.", conexionId);
                return Results.Unauthorized();
            }

            using var _ = AmbitoTenantExplicito.Establecer(verificacion.TenantId!.Value);
            eventoRepositorio.Agregar(new EventoWebhook(conexionId, payload));
            await unitOfWork.SaveChangesAsync(cancellationToken);

            return Results.Accepted();
        });

        return endpoints;
    }

    private static IResult ResponderValidacion(HttpRequest request)
    {
        var tokens = request.Query["validationToken"];
        if (tokens.Count != 1 || string.IsNullOrWhiteSpace(tokens[0]) || tokens[0]!.Length > MaximoCaracteresToken)
            return Results.BadRequest();

        // Graph compara el eco byte a byte: el token va tal cual, sin escapar. No
        // abre XSS porque text/plain con nosniff impide que el navegador lo
        // interprete como HTML; la cabecera se fija aquí además de en
        // UseCabecerasSeguridad para no depender del orden del pipeline.
        request.HttpContext.Response.Headers.XContentTypeOptions = "nosniff";
        return Results.Text(tokens[0]!, "text/plain");
    }
}
