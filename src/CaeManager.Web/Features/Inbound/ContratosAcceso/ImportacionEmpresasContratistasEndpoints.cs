using System.Security.Claims;
using System.Threading.RateLimiting;
using CaeManager.Application.Common;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.ContratosAcceso.Commands.ImportarEmpresasContratistas;
using CaeManager.Domain.Common;
using CaeManager.Infrastructure.Identity;
using CaeManager.Infrastructure.Importacion;
using CaeManager.Infrastructure.Inbound.Importacion;
using CaeManager.Web.Features.Inbound.ContratosAcceso.Recursos;
using CaeManager.Web.Services;
using FluentValidation;
using MediatR;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.Localization;

namespace CaeManager.Web.Features.Inbound.ContratosAcceso;

/// <summary>
/// Importación masiva de Empresas contratistas de Inbound desde XLSX o CSV UTF-8. Antes de reservar un hueco de
/// análisis y leer el fichero con <see cref="ILectorEmpresasContratistasXlsx"/>, aplica la guarda de papel y operación del
/// comando, y exige <c>GestionarInbound</c> y la autoridad de carga masiva. El pipeline de <see cref="ImportarEmpresasContratistasCommand"/>
/// vuelve a aplicar la guarda. El comando vuelve a exigir la capacidad y la autoridad y decide cada fila con el alta
/// mínima (capacidad, alcance de Empresas contratistas y Tenant propietario actual). Devuelve el informe por fila en JSON.
/// La ruta pertenece a Inbound y está fuera del grupo del Núcleo.
/// <para>
/// Controles de la frontera, porque cada fila es un alta con sus consultas y su guardado dentro de la misma petición:
/// roles de carga masiva (<see cref="Roles.ConCargaMasivaCsv"/>: el Gestor CAE da de alta de una en una),
/// token antifalsificación (lo exige ASP.NET al enlazar un <see cref="IFormFile"/>), tope del cuerpo y del fichero
/// (<see cref="TamanoMaximoArchivo"/>), límite de frecuencia por usuario (<see cref="PoliticaLimite"/>) y, solo mientras se lee el
/// libro, el mismo reparto de huecos por Tenant propietario que el análisis de la pantalla de importación
/// (<see cref="LimitadorAnalisisImportacion"/>). El hueco se suelta antes de enviar las altas: retenerlo durante todo el lote
/// dejaría sin análisis a otros Tenants. Si quien importa cancela, no se envían más filas.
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
            .RequireAuthorization(politica => politica.RequireRole(Roles.Administrador, Roles.DireccionCae, Roles.CoordinadorCae))
            .RequireRateLimiting(PoliticaLimite)
            .WithMetadata(new RequestSizeLimitAttribute(TamanoMaximoCuerpo));
        return endpoints;
    }

    /// <summary>
    /// Partición del límite de frecuencia: por usuario (cada importación es trabajo de base de datos de su Tenant, y en una oficina
    /// varios usuarios comparten IP); sin usuario, por IP. El limitador corre después de la autenticación.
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

    private static IReadOnlyList<FilaEmpresaContratistaAImportar> LeerCsv(ReadOnlySpan<byte> datos)
    {
        var salto = datos.IndexOfAny((byte)'\r', (byte)'\n');
        var cabecera = salto < 0 ? datos : datos[..salto];
        return LectorEmpresasContratistasCsv.Leer(datos, cabecera.Contains((byte)';') ? ';' : ',');
    }

    public static async Task<IResult> ImportarAsync(
        IFormFile archivo, ILectorEmpresasContratistasXlsx lector, IMediator mediator, ITenantActual tenantActual,
        ICurrentUserService usuarioActual, IAutorizacionInbound autorizacionInbound,
        IAutorizacionEscrituraEfectiva autorizacionEscrituraEfectiva,
        LimitadorAnalisisImportacion limitador, IStringLocalizer<TextosImportacionEmpresasContratistas> textos,
        CancellationToken cancellationToken)
    {
        var esCsv = archivo.FileName.EndsWith(".csv", StringComparison.OrdinalIgnoreCase);
        var limite = esCsv ? LectorEmpresasContratistasCsv.MaximoBytes : TamanoMaximoArchivo;
        if (archivo.Length == 0 || archivo.Length > limite)
            return Results.Problem(
                textos["ErrorTamano", limite / (1024 * 1024)].Value, statusCode: StatusCodes.Status400BadRequest);

        // Sin Tenant propietario resuelto no hay a quién importar: no es «ocupado».
        if (tenantActual.TenantId is not { } tenantId || tenantId == Guid.Empty)
            return Results.Problem(textos["ErrorSinOrganizacion"].Value, statusCode: StatusCodes.Status403Forbidden);

        var papel = await usuarioActual.ObtenerPapelActivoAsync();
        if (CriterioDePapel.ObtenerRechazoDeComando(papel, esInbound: true, esAutoservicio: false) is { } rechazo)
            return ResponderFallo(rechazo);

        if (!await autorizacionInbound.TieneAsync(CapacidadInbound.GestionarInbound, cancellationToken))
            return ResponderFallo(AutorizacionInboundErrores.SinCapacidad);

        if (await autorizacionEscrituraEfectiva.ObtenerAutoridadCargaMasivaAsync(cancellationToken) == AutoridadCargaMasiva.Ninguna)
            return ResponderFallo(ImportarEmpresasContratistasCommandHandler.SinAutoridadCargaMasiva);

        IReadOnlyList<FilaEmpresaContratistaAImportar> filas;
        using (var permiso = await limitador.IntentarEntrarAsync(tenantId, cancellationToken))
        {
            if (permiso is null)
                return Results.Problem(textos["ErrorOcupado"].Value, statusCode: StatusCodes.Status429TooManyRequests);

            await using var memoria = new MemoryStream();
            await archivo.CopyToAsync(memoria, cancellationToken);
            memoria.Position = 0;

            try
            {
                filas = esCsv ? LeerCsv(memoria.GetBuffer().AsSpan(0, (int)memoria.Length)) : lector.Leer(memoria);
            }
            catch (Exception lectura) when (lectura is not OperationCanceledException)
            {
                // Un fichero que el lector rechaza o que ClosedXML no sabe abrir es un dato del usuario, no un fallo del servidor.
                // El texto es fijo: no repite el mensaje de la excepción, ni el nombre del archivo ni su contenido.
                return Results.Problem(
                    textos["ErrorArchivo", ImportarEmpresasContratistasCommand.MaximoFilas].Value,
                    statusCode: StatusCodes.Status400BadRequest);
            }
        }

        // Antes de enviar: el validador del comando lanzaría, y LoggingBehavior lo contaría como fallo del sistema.
        if (filas.Count == 0)
            return Results.Problem(
                textos["ErrorArchivo", ImportarEmpresasContratistasCommand.MaximoFilas].Value,
                statusCode: StatusCodes.Status400BadRequest);

        Result<InformeImportacionEmpresasContratistas> resultado;
        try
        {
            resultado = await mediator.Send(new ImportarEmpresasContratistasCommand(filas), cancellationToken);
        }
        catch (ValidationException)
        {
            // Defensa: el lector ya acota las filas; si el comando rechaza el fichero entero, la respuesta es la misma.
            return Results.Problem(
                textos["ErrorArchivo", ImportarEmpresasContratistasCommand.MaximoFilas].Value,
                statusCode: StatusCodes.Status400BadRequest);
        }

        if (resultado.EsFallido)
            return ResponderFallo(resultado.Error);

        return Results.Ok(resultado.Valor);
    }

    private static IResult ResponderFallo(Error error) =>
        Results.Problem(error.Mensaje,
            statusCode: EsDenegacion(error.Codigo) ? StatusCodes.Status403Forbidden : StatusCodes.Status400BadRequest);

    /// <summary>Capacidad, autoridad de carga masiva o cualquier denegación del pipeline (<c>Autorizacion.…</c>): 403, no 400.</summary>
    private static bool EsDenegacion(string codigo) =>
        codigo == AutorizacionInboundErrores.SinCapacidad.Codigo
        || codigo == ImportarEmpresasContratistasCommandHandler.SinAutoridadCargaMasiva.Codigo
        || codigo.StartsWith("Autorizacion.", StringComparison.Ordinal);
}

/// <summary>
/// Política <see cref="ImportacionEmpresasContratistasEndpoints.PoliticaLimite"/> tal como se registra en <c>AddRateLimiter</c>:
/// reparte con <see cref="ImportacionEmpresasContratistasEndpoints.Particion"/> y tiene su propio rechazo. El 429 sale vacío, y
/// sin apagar las páginas de estado <c>UseStatusCodePagesWithReExecute("/not-found")</c> lo reejecutaría hacia la página de «no
/// encontrado» (mismo motivo que la política del alta autónoma).
/// </summary>
public sealed class PoliticaLimiteImportacionEmpresasContratistas(IConfiguration configuracion) : IRateLimiterPolicy<string>
{
    public const string ClaveLimitePorMinuto = "RateLimiting:ImportacionEmpresasContratistas:LimitePorMinuto";

    private readonly int _porMinuto = configuracion.GetValue(ClaveLimitePorMinuto, 5);

    public Func<OnRejectedContext, CancellationToken, ValueTask>? OnRejected { get; } = Rechazar;

    public RateLimitPartition<string> GetPartition(HttpContext httpContext) =>
        ImportacionEmpresasContratistasEndpoints.Particion(httpContext, _porMinuto);

    public static ValueTask Rechazar(OnRejectedContext contexto, CancellationToken _)
    {
        if (contexto.HttpContext.Features.Get<IStatusCodePagesFeature>() is { } paginasEstado)
            paginasEstado.Enabled = false;

        return ValueTask.CompletedTask;
    }
}
