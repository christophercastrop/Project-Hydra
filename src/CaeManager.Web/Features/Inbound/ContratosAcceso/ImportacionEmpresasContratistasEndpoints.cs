using System.Security.Claims;
using System.Threading.RateLimiting;
using CaeManager.Application.Common;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.ContratosAcceso.Commands.ImportarEmpresasContratistas;
using CaeManager.Domain.Common;
using CaeManager.Infrastructure.Identity;
using CaeManager.Infrastructure.Importacion;
using CaeManager.Web.Features.Inbound.ContratosAcceso.Recursos;
using CaeManager.Web.Services;
using FluentValidation;
using MediatR;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Localization;

namespace CaeManager.Web.Features.Inbound.ContratosAcceso;

/// <summary>
/// Importación masiva de Empresas contratistas de Inbound desde un .xlsx (IN-34, parte 2): sube el fichero por formulario, lo lee
/// con <see cref="ILectorEmpresasContratistasXlsx"/> y envía <see cref="ImportarEmpresasContratistasCommand"/>, que decide cada
/// fila con el alta mínima (capacidad <c>GestionarInbound</c>, alcance de Empresas contratistas, Tenant propietario actual).
/// Devuelve el informe por fila en JSON. Fuera del grupo del Núcleo, como la bitácora: es de Inbound y lo decide el comando.
/// <para>
/// Controles de la frontera, porque cada fila es un alta con sus consultas y su guardado dentro de la misma petición:
/// roles de escritura (el de solo lectura, el de control de acceso y el rol Cliente no importan), token antifalsificación (lo
/// exige ASP.NET al enlazar un <see cref="IFormFile"/>), tope del cuerpo y del fichero (<see cref="TamanoMaximoArchivo"/>),
/// límite de frecuencia por usuario (<see cref="PoliticaLimite"/>) y el mismo reparto de huecos por Tenant propietario que el
/// análisis de la pantalla de importación (<see cref="LimitadorAnalisisImportacion"/>), retenido hasta terminar la importación.
/// Si quien importa cancela, no se envían más filas.
/// </para>
/// </summary>
public static class ImportacionEmpresasContratistasEndpoints
{
    public const string Ruta = "/inbound/empresas-contratistas/importar";

    public const string PoliticaLimite = "InboundImportacionEmpresasContratistas";

    /// <summary>El mismo tope que el de la pantalla de importación para un .xlsx de una hoja.</summary>
    public const long TamanoMaximoArchivo = 5L * 1024 * 1024;

    /// <summary>El fichero más el resto del formulario (token y cabeceras de las partes).</summary>
    public const long TamanoMaximoCuerpo = TamanoMaximoArchivo + 64 * 1024;

    public static IEndpointRouteBuilder MapImportacionEmpresasContratistasEndpoints(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapPost(Ruta, ImportarAsync)
            .RequireAuthorization(politica => politica.RequireRole(
                Roles.Administrador, Roles.DireccionCae, Roles.CoordinadorCae, Roles.GestorCae))
            .RequireRateLimiting(PoliticaLimite)
            .WithMetadata(new RequestSizeLimitAttribute(TamanoMaximoCuerpo));
        return endpoints;
    }

    /// <summary>
    /// Partición del límite de frecuencia: por usuario (cada importación es trabajo de base de datos de su Tenant, y en una oficina
    /// varios Gestores CAE comparten IP); sin usuario, por IP. El limitador corre después de la autenticación.
    /// </summary>
    public static RateLimitPartition<string> Particion(HttpContext contexto, int importacionesPorMinuto)
    {
        var usuario = contexto.User.FindFirstValue(ClaimTypes.NameIdentifier);
        var clave = usuario is null ? $"ip:{LimitadorApiPublica.IpDelCliente(contexto)}" : $"usuario:{usuario}";
        return RateLimitPartition.GetFixedWindowLimiter(clave, _ => new FixedWindowRateLimiterOptions
        {
            PermitLimit = importacionesPorMinuto,
            Window = TimeSpan.FromMinutes(1),
            QueueLimit = 0,
        });
    }

    public static async Task<IResult> ImportarAsync(
        IFormFile archivo, ILectorEmpresasContratistasXlsx lector, IMediator mediator, ITenantActual tenantActual,
        LimitadorAnalisisImportacion limitador, IStringLocalizer<TextosImportacionEmpresasContratistas> textos,
        CancellationToken cancellationToken)
    {
        if (archivo.Length == 0 || archivo.Length > TamanoMaximoArchivo)
            return Results.Problem(
                textos["ErrorTamano", TamanoMaximoArchivo / (1024 * 1024)].Value, statusCode: StatusCodes.Status400BadRequest);

        using var permiso = await limitador.IntentarEntrarAsync(tenantActual.TenantId, cancellationToken);
        if (permiso is null)
            return Results.Problem(textos["ErrorOcupado"].Value, statusCode: StatusCodes.Status429TooManyRequests);

        await using var memoria = new MemoryStream();
        await archivo.CopyToAsync(memoria, cancellationToken);
        memoria.Position = 0;

        IReadOnlyList<FilaEmpresaContratistaAImportar> filas;
        try
        {
            filas = lector.Leer(memoria);
        }
        catch (ArchivoRechazadoException rechazo)
        {
            // Mensaje pensado para enseñarse: no cita el nombre del archivo ni su contenido.
            return Results.Problem(rechazo.Message, statusCode: StatusCodes.Status400BadRequest);
        }

        Result<InformeImportacionEmpresasContratistas> resultado;
        try
        {
            resultado = await mediator.Send(new ImportarEmpresasContratistasCommand(filas), cancellationToken);
        }
        catch (ValidationException invalida)
        {
            // El fichero entero (sin filas o sobre el tope): lo valida el comando antes de su handler.
            return Results.Problem(
                string.Join(" ", invalida.Errors.Select(e => e.ErrorMessage).Distinct()),
                statusCode: StatusCodes.Status400BadRequest);
        }

        if (resultado.EsFallido)
            return Results.Problem(
                resultado.Error.Mensaje,
                statusCode: resultado.Error.Codigo == AutorizacionInboundErrores.SinCapacidad.Codigo
                    ? StatusCodes.Status403Forbidden
                    : StatusCodes.Status400BadRequest);

        return Results.Ok(resultado.Valor);
    }
}
