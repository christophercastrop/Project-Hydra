using CaeManager.Application.Inbound.InformacionCentro;
using CaeManager.Infrastructure.Identity;
using CaeManager.Web.Services;
using MediatR;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.Net.Http.Headers;

namespace CaeManager.Web.Features.Inbound.TenantTec;

/// <summary>
/// El PDF de una versión de la Información del Centro, en línea, para el visor de «Firmar información del Centro» del
/// Tenant TEC (B-29 PR 4). Sirve el <c>VersionId</c> exacto de la ruta por <see cref="DescargarInformacionCentroTecQuery"/>, la
/// misma consulta autorizada que la descarga (ParticipanteTec y Administrador, lectura efectiva en un contrato de acceso del
/// Centro, almacén del Tenant propietario y huella SHA-256 publicada): este endpoint no decide nada, solo da forma HTTP.
///
/// <para>
/// Falla cerrado con 404 sin un byte ni cabecera de descarga: versión inexistente, de otro Centro, sustituida, sin lectura o con
/// una huella que no coincide dan la misma respuesta. Cabeceras: sin caché, <c>inline</c> con nombre, <c>nosniff</c> y, solo en
/// esta respuesta, incrustable en el mismo origen (<see cref="CabecerasSeguridadExtensions.PermitirIncrustacionEnMismoOrigen"/>,
/// el mecanismo del visor de Documentos); el resto de la aplicación sigue en <c>X-Frame-Options: DENY</c>. Solo la cookie de
/// sesión, como <c>/documentos/{id}/archivo</c>.
/// </para>
/// </summary>
public static class InformacionCentroTecEndpoints
{
    public const string Plantilla = "/inbound/informacion-centro-tec/versiones/{versionId:guid}/archivo";

    /// <summary>La ruta concreta, a partir de <see cref="Plantilla"/>: un único literal de ruta en el fichero, el que cataloga <c>EndpointsQueSirvenBinariosEstanCatalogadosTests</c>.</summary>
    public static string Ruta(Guid versionId) =>
        Plantilla.Replace("{versionId:guid}", versionId.ToString(), StringComparison.Ordinal);

    public static IEndpointRouteBuilder MapInformacionCentroTecEndpoints(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet(Plantilla, ServirAsync)
            .RequireAuthorization(new AuthorizeAttribute
            {
                AuthenticationSchemes = IdentityConstants.ApplicationScheme,
                Roles = Roles.Administrador,
            })
            // Con encargo de administración no pleno el área AutorizacionesLectura está excluida: la consulta ya lo niega, y la ruta
            // tampoco se abre.
            .ExcluidoDelEncargoDeAdministracion();
        return endpoints;
    }

    /// <summary>Manejador con nombre, y no una lambda, para probarlo sin levantar el host (como <c>ArchivoValidacionInboundEndpoints</c>).</summary>
    public static async Task<IResult> ServirAsync(
        Guid versionId, HttpContext contexto, ISender mediator, ILoggerFactory fabricaRegistro, CancellationToken cancellationToken)
    {
        ArchivoInformacionCentroDescargado? archivo;
        try
        {
            archivo = await mediator.Send(new DescargarInformacionCentroTecQuery(versionId), cancellationToken);
        }
        catch (Exception ex) when (ErroresLecturaSensible.EsMapeable(ex))
        {
            return Incrustable(contexto, ErroresLecturaSensible.Responder(contexto, ex, versionId,
                fabricaRegistro.CreateLogger(typeof(InformacionCentroTecEndpoints).FullName!)));
        }

        if (archivo is null)
            return Incrustable(contexto, Results.NotFound());

        CabecerasArchivoSensible.ProhibirCache(contexto);
        contexto.Response.Headers.XContentTypeOptions = "nosniff";

        // En línea y con el nombre del documento; «Descargar» sigue siendo la descarga de la pantalla.
        var disposicion = new ContentDispositionHeaderValue("inline");
        disposicion.SetHttpFileName(archivo.NombreArchivo);
        contexto.Response.Headers.ContentDisposition = disposicion.ToString();

        contexto.PermitirIncrustacionEnMismoOrigen();
        return Results.File(archivo.Contenido, archivo.TipoMime, enableRangeProcessing: true);
    }

    /// <summary>
    /// El rechazo también se puede incrustar en el mismo origen y sin página de estado, para que el visor quede en blanco en
    /// vez de enseñar la página de error del navegador por <c>X-Frame-Options: DENY</c> o el HTML de la aplicación. No lleva
    /// cuerpo ni dato alguno.
    /// </summary>
    private static IResult Incrustable(HttpContext contexto, IResult rechazo)
    {
        if (contexto.Features.Get<Microsoft.AspNetCore.Diagnostics.IStatusCodePagesFeature>() is { } paginasDeEstado)
            paginasDeEstado.Enabled = false;
        contexto.PermitirIncrustacionEnMismoOrigen();
        return rechazo;
    }
}
