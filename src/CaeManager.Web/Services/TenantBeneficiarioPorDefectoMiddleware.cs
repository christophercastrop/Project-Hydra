using CaeManager.Application.Common;
using CaeManager.Application.Operaciones;
using CaeManager.Application.Tenants;
using CaeManager.Application.Tenants.Queries.ObtenerClientesAutorizados;
using CaeManager.Web.Components.Account;
using MediatR;
using Microsoft.AspNetCore.DataProtection;

namespace CaeManager.Web.Services;

/// <summary>
/// Decisión 5 del propietario del producto (2026-09-26, contrato del selector de
/// Tenant beneficiario): si la cartera de un Gestor CAE tiene exactamente un
/// Tenant beneficiario externo y su Tenant de origen no está gestionado, ese
/// Tenant es el activo por defecto, revalidado igual que una selección explícita.
///
/// <para>
/// <b>Dónde se fija</b>: en la ausencia de cookie de selección, no solo en el
/// primer inicio de sesión. La cookie dura 8 h y la de sesión más; si solo se
/// fijara al entrar, al caducar la selección el Gestor CAE volvería a un Tenant
/// de origen que no gestiona. Se evalúa solo en una navegación de página
/// (<see cref="NavegacionDePagina"/>), nunca
/// en <c>/_blazor</c>, en un POST ni en una llamada de fondo.
/// </para>
///
/// <para>
/// <b>Cómo, sin tocar el fallo cerrado de <see cref="RolEfectivoDelWorkspaceMiddleware"/></b>:
/// este middleware no cambia el contexto de la petición en curso. Emite la misma
/// cookie que emitiría el POST a <c>/cuenta/cliente-activo</c> —el mismo token,
/// con la operación que elige el mismo predicado
/// (<see cref="TenantsBeneficiariosAutorizados"/>)— y redirige a la misma URL. La
/// petición siguiente llega con la cookie y pasa por la sustitución de rol y la
/// revalidación exactamente como una selección explícita; nada de este
/// middleware llega a decidir un rol ni a autorizar una lectura. Si algo falla,
/// la petición sigue en el Tenant de origen, que siempre está autorizado.
/// </para>
///
/// <para>
/// Si el usuario vuelve a su Tenant de origen a propósito, el endpoint lo
/// recuerda (<see cref="CookieDeContextoTenant.NombreOrigenElegido"/>, 8 h) y
/// aquí no se le vuelve a activar el Tenant por defecto mientras dure. Un usuario
/// sin Tenant por defecto se marca durante
/// <see cref="CookieDeContextoTenant.VigenciaDefectoEvaluado"/> para no repetir
/// la consulta en cada navegación.
/// </para>
/// </summary>
public class TenantBeneficiarioPorDefectoMiddleware(RequestDelegate siguiente)
{
    public async Task InvokeAsync(
        HttpContext contexto,
        IMediator mediator,
        ICurrentUserService currentUserService,
        IOperacionesQueryContext operacionesContext,
        ITenantsQueryContext tenantsContext,
        IDataProtectionProvider dataProtectionProvider,
        ILogger<TenantBeneficiarioPorDefectoMiddleware> logger)
    {
        if (!DebeEvaluarse(contexto))
        {
            await siguiente(contexto);
            return;
        }

        string? destino = null;
        try
        {
            destino = await FijarTenantPorDefectoAsync(
                contexto, mediator, currentUserService, operacionesContext, tenantsContext, dataProtectionProvider);
        }
        catch (OperationCanceledException) when (contexto.RequestAborted.IsCancellationRequested)
        {
            return;
        }
        catch (Exception ex)
        {
            // Fallar aquí no puede conceder nada: la petición sigue en el Tenant
            // de origen. Se registra y se sirve la página.
            logger.LogWarning("No se pudo evaluar el Tenant beneficiario por defecto; la petición sigue en el Tenant de origen. {Diagnostico}", DiagnosticoExcepcion.Describir(ex));
        }

        if (destino is not null)
        {
            contexto.Response.Redirect(destino);
            return;
        }

        await siguiente(contexto);
    }

    public static bool DebeEvaluarse(HttpContext contexto)
    {
        var peticion = contexto.Request;
        return contexto.User.Identity?.IsAuthenticated == true
               && !ContextoExtension.Es(contexto)
               && HttpMethods.IsGet(peticion.Method)
               && !CookieDeContextoTenant.HaySeleccion(peticion)
               // Las páginas de cuenta (inicio y cierre de sesión, 2FA, cambio de
               // contraseña) no dependen del Tenant activo.
               && !peticion.Path.StartsWithSegments("/cuenta", StringComparison.OrdinalIgnoreCase)
               // El alta autónoma tampoco, y además lleva secretos en la consulta (el token de
               // /alta/verificar): la redirección los copiaría en Location, y de ahí al historial,
               // a los registros del proxy y al Referer.
               && !peticion.Path.StartsWithSegments("/alta", StringComparison.OrdinalIgnoreCase)
               && NavegacionDePagina.Es(peticion);
    }

    /// <returns>La URL a la que redirigir tras fijar la cookie, o <c>null</c> si no hay Tenant por defecto.</returns>
    public static async Task<string?> FijarTenantPorDefectoAsync(
        HttpContext contexto,
        IMediator mediator,
        ICurrentUserService currentUserService,
        IOperacionesQueryContext operacionesContext,
        ITenantsQueryContext tenantsContext,
        IDataProtectionProvider dataProtectionProvider)
    {
        var cancelacion = contexto.RequestAborted;

        if (await currentUserService.ObtenerUsuarioActualIdAsync() is not { } usuarioId
            || await currentUserService.ObtenerTenantOrigenIdAsync() is not { } tenantOrigenId
            || CookieDeContextoTenant.OrigenElegido(contexto.Request, usuarioId)
            || CookieDeContextoTenant.DefectoEvaluado(contexto.Request, usuarioId))
            return null;

        var autorizados = await mediator.Send(new ObtenerClientesAutorizadosQuery(), cancelacion);
        if (ClientesAutorizados.TenantPorDefecto(autorizados) is not { } porDefecto)
        {
            // Sin Tenant por defecto: no repetir la consulta en cada página.
            CookieDeContextoTenant.RecordarDefectoEvaluado(contexto, usuarioId);
            return null;
        }

        // La misma operación que embebería el POST: la selección por defecto se
        // revalida por ella en cada petición, igual que una explícita.
        if (await TenantsBeneficiariosAutorizados.OperacionQueAutorizaAsync(
                operacionesContext, tenantsContext, usuarioId,
                tenantOrigenId, porDefecto.TenantId,
                await currentUserService.ObtenerPerfilQueDecideAlcanceAsync(), DateTime.UtcNow, cancelacion)
            is not { } asignacionOperacionId)
            return null;

        // Auditada como la del selector, con su propio origen y antes de la cookie (D-6 b, R-2): si no queda
        // registrada, la excepción la recoge InvokeAsync y la petición sigue en el Tenant de origen.
        var token = CookieDeContextoTenant.ProtegerSeleccion(
            dataProtectionProvider, usuarioId, porDefecto.TenantId, asignacionOperacionId);
        if (contexto.RequestServices?.GetService<CaeManager.Application.Auditoria.IRegistroCambioContexto>() is { } registro)
            await registro.RegistrarCambioAsync(
                porDefecto.TenantId, asignacionOperacionId,
                CaeManager.Application.Auditoria.RegistroCambioContextoService.OrigenPorDefecto,
                CookieDeContextoTenant.VersionDe(token), cancelacion);
        CookieDeContextoTenant.EmitirSeleccion(contexto, token);

        // Saneada: una ruta pedida como «//otro-sitio» no puede volverse una
        // redirección fuera de la aplicación.
        return RedireccionLocal.Sanear(
            $"{contexto.Request.PathBase}{contexto.Request.Path}{contexto.Request.QueryString}");
    }
}

public static class TenantBeneficiarioPorDefectoMiddlewareExtensions
{
    /// <summary>
    /// Después de <c>UseAuthentication</c> y de
    /// <c>UseSesionPrivilegiadaSinRolDeNegocio</c>, y ANTES de
    /// <c>UseRolEfectivoDelWorkspace</c>: la redirección tiene que salir antes de
    /// que nada resuelva el Tenant o el rol de esta petición.
    /// </summary>
    public static IApplicationBuilder UseTenantBeneficiarioPorDefecto(this IApplicationBuilder app) =>
        app.UseMiddleware<TenantBeneficiarioPorDefectoMiddleware>();
}
