using CaeManager.Application.Common;
using CaeManager.Web.Documentos;
using CaeManager.Web.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;

namespace CaeManager.Web.Features.Documentos;

/// <summary>
/// El PDF de la fila abierta en la Subida múltiple, para su visor. Se sirve desde el mismo origen, como los demás visores, porque
/// la política de seguridad de contenido no admite marcos con otro origen ni con el contenido en la propia dirección.
/// </summary>
public static class VistaPreviaSubidaMasivaEndpoints
{
    public const string Ruta = "/documentos/subida-masiva/vista-previa/{vale}";

    public static string RutaDe(string vale) => $"/documentos/subida-masiva/vista-previa/{vale}";

    public static IEndpointRouteBuilder MapVistaPreviaSubidaMasivaEndpoints(this IEndpointRouteBuilder endpoints)
    {
        // Solo la cookie de sesión. El vale dice qué archivo; la sesión, si es de quien lo subió (VistasPreviasSubidaMasiva).
        endpoints.MapGet(Ruta, ServirAsync)
            .RequireAuthorization(new AuthorizeAttribute { AuthenticationSchemes = IdentityConstants.ApplicationScheme });
        return endpoints;
    }

    public static async Task<IResult> ServirAsync(
        string vale, HttpContext contexto, VistasPreviasSubidaMasiva vistas, ICurrentUserService usuarioActual)
    {
        CabecerasArchivoSensible.ProhibirCache(contexto);
        if (await usuarioActual.ObtenerUsuarioActualIdAsync() is not { } usuarioId || vistas.Abrir(vale, usuarioId) is not { } flujo)
            return DocumentosEndpoints.RechazoIncrustable(contexto, Results.NotFound());

        contexto.Response.Headers.ContentDisposition = "inline";
        contexto.PermitirIncrustacionEnMismoOrigen();
        return Results.File(flujo, "application/pdf", enableRangeProcessing: true);
    }
}
