using System.Text.Json;
using CaeManager.Application.Common;
using CaeManager.Application.Documentos.AgenteExtension;
using CaeManager.Domain.Common;
using CaeManager.Infrastructure.Autenticacion;
using CaeManager.Infrastructure.Identity;
using CaeManager.Web.Services;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Mvc;

namespace CaeManager.Web.Features.Extension;

/// <summary>
/// El agente de la extensión de navegador, función de demostración local: abrir una tarea desde una Acreditación pendiente,
/// pedir el siguiente paso, contestar a una confirmación y parar.
///
/// <para>
/// Las cuatro rutas exigen el token de extensión (<see cref="Policies.SoloExtension"/>) y el Tenant lo resuelve
/// <see cref="ContextoExtensionMiddleware"/>, como en la entrega de archivos. El alcance lo comprueba
/// <see cref="AgenteExtensionService"/> en cada petición; el <c>estado</c> solo dice de qué tarea se habla
/// (<see cref="EstadoAgenteExtension"/>). Un estado ilegible, caducado, de otro usuario, de otro Tenant o de otra tarea
/// responde el mismo 409.
/// </para>
/// </summary>
public static class AgenteExtensionEndpoints
{
    public const string ClaveActivo = "AgenteExtension:Activo";

    // 150 elementos con sus opciones caben de sobra.
    private const long TamanoMaximoCuerpo = 512 * 1024;

    public sealed record AbrirPeticion(Guid AcreditacionId, string? Dominio);

    public sealed record PasoPeticion(string? Estado, LecturaAgente? Lectura, ResultadoAnteriorAgente? ResultadoAnterior);

    public sealed record ConfirmacionPeticion(string? Estado, Guid ConfirmacionId, bool? Aceptada);

    public sealed record ParadaPeticion(string? Estado);

    public static IEndpointRouteBuilder MapAgenteExtensionEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var tareas = endpoints.MapGroup("/extension/agente/tareas")
            .RequireAuthorization(Policies.SoloExtension)
            .RequireRateLimiting(LimitadorAgenteExtension.Politica)
            .WithMetadata(new RequestSizeLimitAttribute(TamanoMaximoCuerpo))
            .AddEndpointFilter(async (contexto, siguiente) =>
                EstaActivo(
                    contexto.HttpContext.RequestServices.GetRequiredService<IConfiguration>(),
                    contexto.HttpContext.RequestServices.GetRequiredService<IHostEnvironment>())
                    ? await siguiente(contexto)
                    : Fallo(AgenteExtensionService.NoEncontrada));

        tareas.MapPost("", AbrirAsync);
        tareas.MapPost("/{id:guid}/paso", DarPasoAsync);
        tareas.MapPost("/{id:guid}/confirmacion", ConfirmarAsync);
        tareas.MapPost("/{id:guid}/parada", PararAsync);

        return endpoints;
    }

    /// <summary>
    /// Apagado por defecto, y encendido solo responde en Development. Alcance de la demostración: la tarea vive en el
    /// <c>estado</c> que lleva la extensión, no en la base, así que el servidor no recuerda qué pasos se han dado y repetir uno
    /// dentro de sus 30 minutos vuelve a evaluarlo. Llevar la función a otro entorno pide antes una tarea persistida.
    /// </summary>
    public static bool EstaActivo(IConfiguration configuracion, IHostEnvironment entorno) =>
        entorno.IsDevelopment() && configuracion.GetValue(ClaveActivo, defaultValue: false);

    public static async Task<IResult> AbrirAsync(
        HttpRequest solicitud, AgenteExtensionService agente, ICurrentUserService usuarioActual, ITenantActual tenantActual,
        IClienteActivoSeleccionado seleccion, IDataProtectionProvider proteccion, CancellationToken cancellationToken)
    {
        if (await LeerAsync<AbrirPeticion>(solicitud, cancellationToken) is not { } peticion)
            return Fallo(AgenteExtensionService.PeticionInvalida);
        if (await usuarioActual.ObtenerUsuarioActualIdAsync() is not { } usuarioId || tenantActual.TenantId is not { } tenantId)
            return Fallo(AgenteExtensionService.NoEncontrada);

        var apertura = await agente.AbrirAsync(
            peticion.AcreditacionId, peticion.Dominio, usuarioId, tenantId, seleccion.AsignacionOperacionIdSeleccionada, cancellationToken);
        if (apertura.EsFallido)
            return Fallo(apertura.Error);

        var (estado, resumen) = apertura.Valor;
        return Results.Ok(new
        {
            tareaId = estado.TareaId,
            estado = EstadoAgenteExtension.Proteger(proteccion, estado),
            resumen = new
            {
                trabajador = resumen.Trabajador,
                centro = resumen.Centro,
                plataforma = resumen.Plataforma,
                documentos = resumen.Documentos.Select(d => new { acreditacionId = d.AcreditacionId, nombre = d.Nombre }),
            },
            topePasos = ReglasAgenteExtension.TopePasos,
        });
    }

    public static async Task<IResult> DarPasoAsync(
        Guid id, HttpRequest solicitud, AgenteExtensionService agente, ICurrentUserService usuarioActual, ITenantActual tenantActual,
        IClienteActivoSeleccionado seleccion, IDataProtectionProvider proteccion, CancellationToken cancellationToken)
    {
        if (await LeerAsync<PasoPeticion>(solicitud, cancellationToken) is not { } peticion)
            return Fallo(AgenteExtensionService.PeticionInvalida);
        if (await LeerEstadoAsync(id, peticion.Estado, usuarioActual, tenantActual, seleccion, proteccion) is not { } estado)
            return Fallo(AgenteExtensionService.EstadoInvalido);

        return Responder(await agente.DarPasoAsync(estado, peticion.Lectura, peticion.ResultadoAnterior, cancellationToken), proteccion);
    }

    public static async Task<IResult> ConfirmarAsync(
        Guid id, HttpRequest solicitud, AgenteExtensionService agente, ICurrentUserService usuarioActual, ITenantActual tenantActual,
        IClienteActivoSeleccionado seleccion, IDataProtectionProvider proteccion, CancellationToken cancellationToken)
    {
        // Sin una respuesta explícita no hay ni aceptación ni rechazo.
        if (await LeerAsync<ConfirmacionPeticion>(solicitud, cancellationToken) is not { Aceptada: { } aceptada } peticion)
            return Fallo(AgenteExtensionService.PeticionInvalida);
        if (await LeerEstadoAsync(id, peticion.Estado, usuarioActual, tenantActual, seleccion, proteccion) is not { } estado)
            return Fallo(AgenteExtensionService.EstadoInvalido);

        return Responder(await agente.ConfirmarAsync(estado, peticion.ConfirmacionId, aceptada, cancellationToken), proteccion);
    }

    /// <summary>El bucle lo corta la extensión: aquí no hay nada que deshacer, solo se comprueba que la tarea es de quien la para.</summary>
    public static async Task<IResult> PararAsync(
        Guid id, HttpRequest solicitud, ICurrentUserService usuarioActual, ITenantActual tenantActual,
        IClienteActivoSeleccionado seleccion, IDataProtectionProvider proteccion, CancellationToken cancellationToken)
    {
        if (await LeerAsync<ParadaPeticion>(solicitud, cancellationToken) is not { } peticion)
            return Fallo(AgenteExtensionService.PeticionInvalida);

        return await LeerEstadoAsync(id, peticion.Estado, usuarioActual, tenantActual, seleccion, proteccion) is null
            ? Fallo(AgenteExtensionService.EstadoInvalido)
            : Results.NoContent();
    }

    private static async Task<EstadoTareaAgente?> LeerEstadoAsync(
        Guid tareaId, string? estado, ICurrentUserService usuarioActual, ITenantActual tenantActual,
        IClienteActivoSeleccionado seleccion, IDataProtectionProvider proteccion) =>
        await usuarioActual.ObtenerUsuarioActualIdAsync() is { } usuarioId && tenantActual.TenantId is { } tenantId
            ? EstadoAgenteExtension.Leer(proteccion, estado, tareaId, usuarioId, tenantId, seleccion.AsignacionOperacionIdSeleccionada)
            : null;

    private static IResult Responder(Result<PasoTareaAgente> resultado, IDataProtectionProvider proteccion) =>
        resultado.EsFallido
            ? Fallo(resultado.Error)
            : Results.Ok(new
            {
                estado = EstadoAgenteExtension.Proteger(proteccion, resultado.Valor.Estado),
                accion = resultado.Valor.Accion,
                progreso = resultado.Valor.Progreso,
            });

    private static async Task<T?> LeerAsync<T>(HttpRequest solicitud, CancellationToken cancellationToken)
        where T : class
    {
        if (!solicitud.HasJsonContentType())
            return null;

        try
        {
            return await solicitud.ReadFromJsonAsync<T>(cancellationToken);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static IResult Fallo(Error error) => Results.Problem(error.Mensaje, statusCode: error.Codigo switch
    {
        AgenteExtensionService.CodigoPeticionInvalida => StatusCodes.Status400BadRequest,
        AgenteExtensionService.CodigoEstadoInvalido => StatusCodes.Status409Conflict,
        AgenteExtensionService.CodigoModeloNoDisponible => StatusCodes.Status502BadGateway,
        _ => StatusCodes.Status404NotFound,
    });
}