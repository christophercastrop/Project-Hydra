using CaeManager.Application.Blindaje42.Queries.ObtenerJustificanteCertificacionTgssParaDescarga;
using CaeManager.Application.Common;
using CaeManager.Web.Services;
using CaeManager.Web.Services.Autorizacion;
using MediatR;

namespace CaeManager.Web.Features.Blindaje42;

/// <summary>
/// Sirve el justificante de una solicitud de certificación de la TGSS. Endpoint autenticado (FallbackPolicy global de
/// Program.cs) que resuelve el alcance y registra la lectura antes de abrir el archivo (ver
/// <see cref="ObtenerJustificanteCertificacionTgssParaDescargaQuery"/>).
/// </summary>
public static class Blindaje42Endpoints
{
    public static IEndpointRouteBuilder MapBlindaje42Endpoints(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet("/blindaje42/certificaciones/{id:guid}/justificante", ServirJustificanteAsync).DeOutbound();
        return endpoints;
    }

    public static async Task<IResult> ServirJustificanteAsync(
        Guid id, HttpContext contexto, IMediator mediator, IFileStorageService almacenamiento,
        ILoggerFactory fabricaRegistro, CancellationToken cancellationToken)
    {
        var registro = fabricaRegistro.CreateLogger(typeof(Blindaje42Endpoints).FullName!);

        // No pasa por IRegistroAccesoDocumentoSensibleService (DEC-36): la solicitud no tiene TipoDocumentoId del que
        // sacar la categoría. La lectura queda en la auditoría general, que escribe la propia consulta antes de
        // devolver la referencia; si ese registro falla, aquí no llega nada que servir.
        JustificanteParaDescargaDto? justificante;
        try
        {
            justificante = await mediator.Send(new ObtenerJustificanteCertificacionTgssParaDescargaQuery(id), cancellationToken);
        }
        catch (Exception ex) when (ErroresLecturaSensible.EsMapeable(ex))
        {
            return ErroresLecturaSensible.Responder(contexto, ex, id, registro);
        }
        if (justificante is null)
            return Results.NotFound();

        Stream flujo;
        try
        {
            flujo = await almacenamiento.AbrirAsync(justificante.ArchivoRuta, cancellationToken);
        }
        catch (FileNotFoundException)
        {
            return ErroresLecturaSensible.ArchivoAusente(id, registro);
        }
        return Results.File(flujo, TipoContenidoDe(justificante.NombreArchivo), justificante.NombreArchivo, enableRangeProcessing: true);
    }

    /// <summary>El tipo de contenido no se guarda con el justificante: sale de la extensión, y lo desconocido va como binario.</summary>
    private static string TipoContenidoDe(string nombreArchivo) =>
        Path.GetExtension(nombreArchivo).ToLowerInvariant() switch
        {
            ".pdf" => "application/pdf",
            ".png" => "image/png",
            ".jpg" or ".jpeg" => "image/jpeg",
            _ => "application/octet-stream"
        };
}
