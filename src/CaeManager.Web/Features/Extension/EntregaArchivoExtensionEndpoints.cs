using System.Text.Json;
using CaeManager.Application.Common;
using CaeManager.Application.Documentos.Commands.ConfirmarSubidaDesdeExtension;
using CaeManager.Application.Documentos.Queries.PrepararEntregaArchivoExtension;
using CaeManager.Domain.Auditoria;
using CaeManager.Domain.Common;
using CaeManager.Infrastructure.Autenticacion;
using CaeManager.Infrastructure.Identity;
using CaeManager.Web.Features.Documentos;
using CaeManager.Web.Features.Documentos.Recursos;
using CaeManager.Web.Services;
using MediatR;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Localization;

namespace CaeManager.Web.Features.Extension;

/// <summary>
/// Entrega del archivo de una Acreditación pendiente a la extensión de navegador, para que el Gestor CAE lo ponga en el
/// formulario de la plataforma CAE de terceros, con su propia sesión allí. Es la única vía por la que la extensión
/// recibe contenido: <c>/documentos/{id}/archivo</c> solo admite la sesión interactiva.
///
/// <para>
/// <c>POST /extension/acreditaciones/{id}/entrega</c> con <c>{ dominioPortal, admiteConfirmaciones }</c> comprueba cartera, estado, kill switch
/// y portal (<see cref="PrepararEntregaArchivoExtensionQuery"/>) y responde <c>{ ticket, expiraEnUtc, documentoId, caducadaEl, compruebaFirmas, avisoFirma, referenciaFirma }</c>.
/// <c>GET /extension/acreditaciones/{id}/archivo</c> con la cabecera <c>X-Ticket-Entrega</c> repite las comprobaciones
/// con el host fijado en el ticket y sirve el archivo con el registro de acceso a documento sensible. Un ticket
/// inválido, caducado, de otro usuario o de otra Acreditación responde el mismo 404.
/// Con copia vencida exige además la fecha aceptada en <c>X-Confirmar-Caducidad</c> (AAAA-MM-DD).
/// </para>
///
/// <para>
/// Las dos rutas exigen el token de extensión (<see cref="Policies.SoloExtension"/>): la cookie no autentica, así que no
/// hay antifalsificación que validar. Si la petición trae además la cookie de selección, se ignora: el Tenant lo resuelve
/// <see cref="ContextoExtensionMiddleware"/> desde la cabecera de la extensión, y una Sesión Privilegiada no se alcanza
/// por ahí. El ticket queda ligado al Tenant y a la Asignación de Operación con los que se emitió: si al recoger ya no
/// son los que resuelve la petición, responde el mismo 404. Ninguna de las dos rutas anota nada en la Acreditación: eso
/// sigue siendo «Lo he enviado».
/// </para>
/// </summary>
public static class EntregaArchivoExtensionEndpoints
{
    public const string CabeceraTicket = "X-Ticket-Entrega";

    /// <param name="DominioPortal">El host de la pestaña donde va el documento (p. ej. «app.dokify.net»).</param>
    /// <param name="AdmiteConfirmaciones">Solo negocia la interfaz. Nunca sustituye a la aceptación de la copia en el GET.</param>
    public sealed record PrepararEntregaPeticion(string? DominioPortal, bool AdmiteConfirmaciones = false);

    public static IEndpointRouteBuilder MapEntregaArchivoExtensionEndpoints(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapPost("/extension/acreditaciones/{id:guid}/entrega", PrepararAsync)
            .RequireAuthorization(Policies.SoloExtension)
            .RequireRateLimiting(LimitadorEntregaExtension.Politica);

        endpoints.MapGet("/extension/acreditaciones/{id:guid}/archivo", ServirAsync)
            .RequireAuthorization(Policies.SoloExtension)
            .RequireRateLimiting(LimitadorEntregaExtension.Politica);

        return endpoints;
    }

    public static async Task<IResult> PrepararAsync(
        Guid id, HttpRequest solicitud, IMediator mediator, ICurrentUserService usuarioActual,
        ITenantActual tenantActual, IClienteActivoSeleccionado seleccion,
        IDataProtectionProvider dataProtectionProvider, CancellationToken cancellationToken)
    {
        if (id == Guid.Empty)
            return Results.NotFound();

        // Sin cuerpo o sin JSON llega igual a la consulta, que es quien dice «no declaraste el portal».
        var peticion = await LeerPeticionAsync(solicitud, cancellationToken);
        var resultado = await mediator.Send(new PrepararEntregaArchivoExtensionQuery(id, peticion?.DominioPortal), cancellationToken);
        if (resultado.EsFallido)
            return Fallo(resultado.Error);

        if (await usuarioActual.ObtenerUsuarioActualIdAsync() is not { } usuarioId
            || tenantActual.TenantId is not { } tenantId)
            return Results.NotFound();

        if (resultado.Valor.CaducadaEl is not null && peticion?.AdmiteConfirmaciones != true)
        {
            var textos = solicitud.HttpContext.RequestServices.GetRequiredService<IStringLocalizer<TextosDocumentos>>();
            return Results.Problem(textos["ExtensionActualizarPorCaducidad"].Value, statusCode: StatusCodes.Status409Conflict);
        }

        var ticket = TicketEntregaExtension.Proteger(
            dataProtectionProvider, usuarioId, tenantId, seleccion.AsignacionOperacionIdSeleccionada,
            id, resultado.Valor.DocumentoId, resultado.Valor.HostPortal);
        return Results.Ok(new
        {
            ticket,
            expiraEnUtc = DateTime.UtcNow.Add(TicketEntregaExtension.Vigencia),
            resultado.Valor.DocumentoId,
            resultado.Valor.CaducadaEl,
            compruebaFirmas = true,
            avisoFirma = resultado.Valor.Revision?.Mensaje,
            referenciaFirma = resultado.Valor.Revision?.Referencia
        });
    }

    /// <summary>Método con nombre, y no una lambda, para probarlo sin levantar el host (como <see cref="DocumentosEndpoints.ServirArchivoAsync"/>).</summary>
    public static async Task<IResult> ServirAsync(
        Guid id, HttpContext contexto, IMediator mediator, ICurrentUserService usuarioActual,
        ITenantActual tenantActual, IClienteActivoSeleccionado seleccion,
        IDataProtectionProvider dataProtectionProvider, IFileStorageService almacenamiento,
        IRegistroAccesoDocumentoSensibleService registroAcceso, ILoggerFactory fabricaRegistro,
        CancellationToken cancellationToken)
    {
        var ticket = TicketEntregaExtension.Leer(dataProtectionProvider, contexto.Request.Headers[CabeceraTicket].ToString());
        if (ticket is null || ticket.AcreditacionId != id
            || await usuarioActual.ObtenerUsuarioActualIdAsync() != ticket.UsuarioId
            || !TicketEsDeEstaPeticion(ticket, tenantActual, seleccion))
            return Results.NotFound();

        // El ticket no es una foto válida durante un minuto: el kill switch, la cartera o una Acreditación que dejó de
        // estar pendiente surten efecto también aquí. El 404 va sin cuerpo: un Id ajeno no se distingue de un ticket inválido.
        var resultado = await mediator.Send(new PrepararEntregaArchivoExtensionQuery(id, ticket.HostPortal), cancellationToken);
        if (resultado.EsFallido)
            return EstadoDe(resultado.Error) == StatusCodes.Status404NotFound ? Results.NotFound() : Fallo(resultado.Error);
        if (resultado.Valor.DocumentoId != ticket.DocumentoId)
            return Results.NotFound();

        // La extensión confirma la fecha mostrada antes de recoger el PDF. Si venció entre
        // las dos peticiones o se corrigió la fecha, hay que volver a ver el aviso.
        if (resultado.Valor.CaducadaEl is { } fecha &&
            contexto.Request.Headers["X-Confirmar-Caducidad"].ToString() != fecha.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture))
        {
            var textos = contexto.RequestServices.GetRequiredService<IStringLocalizer<TextosDocumentos>>();
            var detalle = contexto.Request.Headers.ContainsKey("X-Confirmar-Caducidad")
                ? textos["ExtensionCaducidadModificada"]
                : textos["ExtensionActualizarPorCaducidad"];
            return Results.Problem(detalle.Value, statusCode: StatusCodes.Status409Conflict);
        }

        if (resultado.Valor.Revision is { } revision &&
            contexto.Request.Headers["X-Confirmar-Firmas"].ToString() != revision.Referencia)
        {
            var textos = contexto.RequestServices.GetRequiredService<IStringLocalizer<TextosDocumentos>>();
            return Results.Problem(textos["ExtensionConfirmarFirma", revision.Mensaje].Value,
                statusCode: StatusCodes.Status409Conflict);
        }

        // La misma lectura con alcance y el mismo registro que una apertura, con su propio tipo de acceso. Sin rangos ni
        // incrustación: lo recoge un fetch de la extensión, no un visor.
        var abierto = await DocumentosEndpoints.AbrirConRegistroAsync(
            ticket.DocumentoId, TipoAccesoDocumentoSensible.EntregaExtension, contexto, mediator, almacenamiento,
            registroAcceso, fabricaRegistro, cancellationToken, resultado.Valor.Revision);
        return abierto.Rechazo ?? Results.File(abierto.Flujo!, "application/pdf");
    }

    /// <summary>
    /// ¿Se emitió el ticket para el mismo Tenant y la misma Asignación de Operación que resuelve ahora la petición? Si la
    /// cartera cambió entre la emisión y la recogida, no: un ticket no sobrevive a la autorización con la que nació.
    /// </summary>
    public static bool TicketEsDeEstaPeticion(
        CargaUtilTicketEntrega ticket, ITenantActual tenantActual, IClienteActivoSeleccionado seleccion) =>
        tenantActual.TenantId == ticket.TenantId
        && seleccion.AsignacionOperacionIdSeleccionada == ticket.AsignacionOperacionId;

    private static async Task<PrepararEntregaPeticion?> LeerPeticionAsync(HttpRequest solicitud, CancellationToken cancellationToken)
    {
        if (!solicitud.HasJsonContentType()) return null;

        try
        {
            return await solicitud.ReadFromJsonAsync<PrepararEntregaPeticion>(cancellationToken);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    // Mismo reparto que «Lo he enviado» (MarcarAcreditacionSubidaEndpoints): no existe y fuera de cartera son el mismo
    // 404; lo que existe pero no se puede entregar es un 409 con su detalle, que la extensión muestra tal cual.
    private static IResult Fallo(Error error) => Results.Problem(error.Mensaje, statusCode: EstadoDe(error));

    private static int EstadoDe(Error error) => error.Codigo switch
    {
        ConfirmarSubidaDesdeExtensionCommandHandler.CodigoConectorInactivo
            or ConfirmarSubidaDesdeExtensionCommandHandler.CodigoPortalAjeno
            or PrepararEntregaArchivoExtensionQueryHandler.CodigoFirmaPendiente
            or PrepararEntregaArchivoExtensionQueryHandler.CodigoHechoParaOtroCliente => StatusCodes.Status409Conflict,
        ConfirmarSubidaDesdeExtensionCommandHandler.CodigoPortalNoDeclarado => StatusCodes.Status400BadRequest,
        _ => StatusCodes.Status404NotFound,
    };
}
