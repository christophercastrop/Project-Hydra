using System.Buffers;
using System.Security.Cryptography;
using System.Text;
using CaeManager.Application.Common;
using CaeManager.Application.Integraciones;
using CaeManager.Domain.Integraciones;
using CaeManager.Infrastructure.Autenticacion;
using CaeManager.Infrastructure.Integraciones;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;

namespace CaeManager.Web.Api.Integraciones;

/// <summary>
/// Webhook de WhatsApp Cloud API (Meta). A diferencia de Microsoft 365 (una
/// URL por conexión), Meta configura UNA sola URL de callback a nivel de
/// app para todas las líneas — por eso la ruta no lleva conexionId: la
/// línea receptora se identifica por el phone_number_id del payload.
///
/// Orden innegociable del POST (Project-Hydra-Negocio/tecnico/docs/MULTITENANCY.md § 8: el secreto se
/// verifica ANTES de confiar en el Tenant propietario): 1) comprobar el formato de
/// X-Hub-Signature-256, 2) leer el cuerpo con límite y verificar su HMAC-SHA256
/// con el App Secret en tiempo constante, 3) resolver el Tenant propietario por
/// phone_number_id, 4) persistir EventoWebhook y responder — Meta exige 200 en menos de 3 s
/// y reintenta agresivamente, así que aquí nunca se procesa nada ni se
/// llama a Meta (Project-Hydra-Negocio/tecnico/ARQUITECTURA-INTEGRACIONES.md § 6.4); el trabajo real lo
/// hace IngestaWebhookWhatsAppHostedService, despertado por la señal.
/// </summary>
public static class WebhookWhatsAppEndpoints
{
    public static IEndpointRouteBuilder MapWebhookWhatsAppEndpoints(this IEndpointRouteBuilder endpoints)
    {
        // P41c: el llamador es un sistema de un tercero, no una persona, y este
        // endpoint es anónimo —no hay identidad de sesión que lo delate—. El
        // filtro va en el GRUPO para que ningún endpoint nuevo lo olvide; sin
        // él, cada escritura de aquí se auditaba como `Desconocido`.
        var grupo = endpoints.MapGroup("/api/integraciones/webhooks/whatsapp")
            .AllowAnonymous()
            .AddEndpointFilter<ActorIntegracionExternaEndpointFilter>();

        // Handshake de verificación del callback (Meta App Dashboard):
        // hub.mode=subscribe + hub.verify_token correcto → eco del challenge.
        grupo.MapGet("/", (
            [FromQuery(Name = "hub.mode")] string? modo,
            [FromQuery(Name = "hub.verify_token")] string? verifyToken,
            [FromQuery(Name = "hub.challenge")] string? challenge,
            IOptions<WhatsAppCloudApiOptions> opciones) =>
        {
            var esperado = opciones.Value.VerifyToken;
            if (modo != "subscribe" || string.IsNullOrWhiteSpace(esperado) || string.IsNullOrWhiteSpace(verifyToken) ||
                !CryptographicOperations.FixedTimeEquals(
                    Encoding.UTF8.GetBytes(verifyToken), Encoding.UTF8.GetBytes(esperado)))
            {
                return Results.StatusCode(StatusCodes.Status403Forbidden);
            }

            return Results.Text(challenge ?? string.Empty, "text/plain");
        });

        grupo.MapPost("/", async (
            HttpRequest request,
            IOptions<WhatsAppCloudApiOptions> opciones,
            IWhatsAppCloudApiClient whatsAppClient,
            IWebhookWhatsAppTenantResolver tenantResolver,
            IEventoWebhookRepository eventoRepositorio,
            IUnitOfWork unitOfWork,
            ISenalIngestaWhatsApp senal,
            ILogger<Program> logger,
            CancellationToken cancellationToken) =>
        {
            var firma = LeerFirma(request.Headers["X-Hub-Signature-256"].FirstOrDefault());
            if (firma is null)
                return RechazarFirma(logger);

            var cuerpo = await LimiteCuerpoWebhook.LeerAsync(request, cancellationToken);
            if (cuerpo is null)
            {
                logger.LogWarning(
                    "Notificación de webhook de WhatsApp rechazada: cuerpo mayor de {Maximo} bytes.", LimiteCuerpoWebhook.MaximoBytes);
                return Results.StatusCode(StatusCodes.Status413PayloadTooLarge);
            }

            var payload = Encoding.UTF8.GetString(cuerpo);

            if (!CoincideFirma(payload, firma, opciones.Value.AppSecret))
                return RechazarFirma(logger);

            // Reparte el sobre firmado por línea ANTES de persistir: si Meta
            // agrupa varias líneas en una notificación, cada tenant recibe
            // solo sus propios entry/changes — nunca el JSON de otro tenant
            // (fuga física de PHI/PII detectada en la auditoría del módulo 6).
            var hayPendientes = false;
            foreach (var fragmento in whatsAppClient.ParticionarPorPhoneNumberId(payload))
            {
                var verificacion = await tenantResolver.ResolverPorPhoneNumberIdAsync(fragmento.PhoneNumberId, cancellationToken);
                if (!verificacion.Verificado)
                {
                    // Línea desconocida (p. ej. dada de baja): se ignora sin
                    // devolver error — un 4xx haría que Meta reintentara para
                    // siempre un payload que nunca vamos a poder atender.
                    logger.LogWarning("Webhook de WhatsApp para un phone_number_id desconocido: {PhoneNumberId}.", fragmento.PhoneNumberId);
                    continue;
                }

                using var _ = AmbitoTenantExplicito.Establecer(verificacion.TenantId!.Value);
                eventoRepositorio.Agregar(new EventoWebhook(verificacion.ConexionIntegracionId!.Value, fragmento.PayloadJson));
                await unitOfWork.SaveChangesAsync(cancellationToken);
                hayPendientes = true;
            }

            if (hayPendientes)
                senal.Despertar();

            return Results.Ok();
        });

        return endpoints;
    }

    /// <summary>Pública solo para poder testearla directamente (función pura, sin InternalsVisibleTo en CaeManager.Web).</summary>
    public static bool FirmaValida(string payload, string? cabecera, string? appSecret)
    {
        var firma = LeerFirma(cabecera);
        return firma is not null && CoincideFirma(payload, firma, appSecret);
    }

    private static byte[]? LeerFirma(string? cabecera)
    {
        const string prefijo = "sha256=";
        if (cabecera is null || cabecera.Length != prefijo.Length + SHA256.HashSizeInBytes * 2 ||
            !cabecera.StartsWith(prefijo, StringComparison.Ordinal))
        {
            return null;
        }

        var recibida = new byte[SHA256.HashSizeInBytes];
        return Convert.FromHexString(cabecera.AsSpan(prefijo.Length), recibida, out _, out _) == OperationStatus.Done
            ? recibida
            : null;
    }

    private static bool CoincideFirma(string payload, byte[] recibida, string? appSecret)
    {
        if (string.IsNullOrWhiteSpace(appSecret))
            return false;

        var esperada = HMACSHA256.HashData(Encoding.UTF8.GetBytes(appSecret), Encoding.UTF8.GetBytes(payload));
        return CryptographicOperations.FixedTimeEquals(esperada, recibida);
    }

    private static IResult RechazarFirma(ILogger logger)
    {
        logger.LogWarning("Notificación de webhook de WhatsApp rechazada: firma X-Hub-Signature-256 inválida o ausente.");
        return Results.Unauthorized();
    }
}
