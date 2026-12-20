using CaeManager.Application.Inbound.ContratosAcceso.EvidenciasInbound;
using CaeManager.Application.Inbound.ContratosAcceso.Queries.ObtenerLecturaInbound;
using CaeManager.Web.Features.Inbound.Validacion;
using CaeManager.Web.Services;
using MediatR;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.Net.Http.Headers;

namespace CaeManager.Web.Features.Inbound.ContratosAcceso;

/// <summary>
/// La copia del certificado de aptitud que el Tenant TCE guardó al validarlo, pedida desde la ficha del contrato de acceso.
/// La autoridad y el registro de la apertura son de <see cref="ObtenerCopiaCertificadoAptitudQuery"/>; toda negativa es el
/// mismo 404, sin un byte ni cabecera de descarga. No depende de <see cref="OpcionesValidacionInbound"/>: lee una copia
/// propia y no el original del Tenant TEC.
/// </summary>
public static class CopiaCertificadoAptitudEndpoints
{
    public const string Plantilla = "/inbound/evidencias/{evidenciaId:guid}/certificado";

    public static string Ruta(Guid evidenciaId) =>
        Plantilla.Replace("{evidenciaId:guid}", evidenciaId.ToString(), StringComparison.Ordinal);

    public static IEndpointRouteBuilder MapCopiaCertificadoAptitudEndpoints(this IEndpointRouteBuilder endpoints)
    {
        // Solo la cookie de sesión y los roles que validan; Application vuelve a decidir con el rol efectivo.
        endpoints.MapGet(Plantilla, ServirAsync)
            .RequireAuthorization(new AuthorizeAttribute
            {
                AuthenticationSchemes = IdentityConstants.ApplicationScheme,
                Roles = ArchivoValidacionInboundEndpoints.RolesQueValidan,
            });
        return endpoints;
    }

    public static async Task<IResult> ServirAsync(
        Guid evidenciaId, HttpContext contexto, ISender mediator, ILoggerFactory fabricaRegistro, CancellationToken cancellationToken)
    {
        ContenidoArchivoInboundDto? copia;
        try
        {
            copia = await mediator.Send(new ObtenerCopiaCertificadoAptitudQuery(evidenciaId), cancellationToken);
        }
        catch (Exception ex) when (ErroresLecturaSensible.EsMapeable(ex))
        {
            return ErroresLecturaSensible.Responder(contexto, ex, evidenciaId,
                fabricaRegistro.CreateLogger(typeof(CopiaCertificadoAptitudEndpoints).FullName!));
        }

        if (copia is null)
            return Results.NotFound();

        CabecerasArchivoSensible.ProhibirCache(contexto);

        // Nombre genérico: ni la referencia del almacén ni el Trabajador.
        var disposicion = new ContentDispositionHeaderValue("inline");
        disposicion.SetHttpFileName("certificado-de-aptitud" + ArchivoValidacionInboundEndpoints.Extension(copia.TipoMime));
        contexto.Response.Headers.ContentDisposition = disposicion.ToString();

        return Results.File(copia.Contenido, copia.TipoMime);
    }
}
