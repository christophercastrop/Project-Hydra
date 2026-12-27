using System.Security.Claims;
using CaeManager.Application.Common;
using Serilog.AspNetCore;
using Serilog.Events;

namespace CaeManager.Web.Services;

/// <summary>
/// La línea que Serilog escribe por cada petición HTTP: correlacionada con el Tenant y el usuario, y con la ruta por
/// <see cref="ValoresParaLog"/>, como el resto del registro.
/// </summary>
public static class RegistroDePeticiones
{
    public static void Configurar(RequestLoggingOptions opciones)
    {
        // Las mismas propiedades que pone Serilog por defecto, que son las de su plantilla; solo cambia la ruta.
        opciones.GetMessageTemplateProperties = (contextoHttp, ruta, milisegundos, codigo) =>
        [
            new LogEventProperty("RequestMethod", new ScalarValue(contextoHttp.Request.Method)),
            new LogEventProperty("RequestPath", new ScalarValue(ValoresParaLog.Sanear(ruta))),
            new LogEventProperty("StatusCode", new ScalarValue(codigo)),
            new LogEventProperty("Elapsed", new ScalarValue(milisegundos)),
        ];

        // Corre al cerrar la petición, cuando el Tenant ya está resuelto: por eso los servicios se piden a RequestServices
        // y no por constructor. ITenantActual es scoped y este callback lo comparte un middleware singleton. Es lo que hace
        // que la traza HTTP (descargas de documentos, exports, endpoints de identidad) salga correlacionada con el Tenant
        // igual que la de MediatR, que se correlaciona en LoggingBehavior.
        opciones.EnrichDiagnosticContext = (contextoDiagnostico, contextoHttp) =>
        {
            var tenantActual = contextoHttp.RequestServices.GetService<ITenantActual>();
            if (tenantActual?.TenantId is { } tenantId)
                contextoDiagnostico.Set("TenantId", tenantId);

            var usuarioId = contextoHttp.User.FindFirst(ClaimTypes.NameIdentifier)?.Value;
            if (!string.IsNullOrEmpty(usuarioId))
                contextoDiagnostico.Set("UsuarioId", usuarioId);
        };
    }
}
