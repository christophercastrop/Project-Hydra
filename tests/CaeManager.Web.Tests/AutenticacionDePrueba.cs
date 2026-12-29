using System.Security.Claims;
using Bunit;
using CaeManager.Application.Common;
using CaeManager.Infrastructure.Identity;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Authorization.Infrastructure;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace CaeManager.Web.Tests;

/// <summary>
/// Los disparadores de escritura de las páginas viven dentro de <c>SoloConEscritura</c>
/// (un <c>AuthorizeView</c>), que necesita un estado de autenticación y un servicio de
/// autorización. Los tests que montan una página para probar otra cosa —no el permiso—
/// se identifican como un rol con escritura, igual que lo haría un Gestor CAE real; los
/// que sí prueban el permiso (<c>SoloLecturaEnLaInterfazTests</c>) eligen su rol.
/// </summary>
internal static class AutenticacionDePrueba
{
    public static void ConRolDeEscritura(this BunitContext ctx, string rol = Roles.GestorCae, Guid? usuarioId = null)
    {
        ctx.Services.AddScoped<AuthenticationStateProvider>(_ => new Autenticacion(rol, usuarioId));
        ctx.Services.AddAuthorizationCore();
        ctx.Services.AddScoped<IAuthorizationService, AutorizacionPorRoles>();
        ctx.Services.AddCascadingAuthenticationState();
        // Quien puede escribir puede elegir archivos, y leerlos reserva memoria. La prueba que lo mire registra el suyo.
        ctx.Services.TryAddSingleton<IPresupuestoMemoriaDocumentos>(_ => new PresupuestoMemoriaDocumentos(
            Options.Create(new OpcionesPresupuestoMemoriaDocumentos()), TimeProvider.System));
    }

    private sealed class Autenticacion(string rol, Guid? usuarioId) : AuthenticationStateProvider
    {
        public override Task<AuthenticationState> GetAuthenticationStateAsync()
        {
            List<Claim> claims = [new(ClaimTypes.Role, rol)];
            if (usuarioId is { } id)
                claims.Add(new Claim(ClaimTypes.NameIdentifier, id.ToString()));
            return Task.FromResult(new AuthenticationState(new ClaimsPrincipal(new ClaimsIdentity(claims, "test"))));
        }
    }

    private sealed class AutorizacionPorRoles : IAuthorizationService
    {
        public Task<AuthorizationResult> AuthorizeAsync(
            ClaimsPrincipal user, object? resource, IEnumerable<IAuthorizationRequirement> requirements)
        {
            var cumple = requirements.All(r => r switch
            {
                RolesAuthorizationRequirement roles => roles.AllowedRoles.Any(user.IsInRole),
                DenyAnonymousAuthorizationRequirement => user.Identity?.IsAuthenticated == true,
                _ => true
            });
            return Task.FromResult(cumple ? AuthorizationResult.Success() : AuthorizationResult.Failed());
        }

        public Task<AuthorizationResult> AuthorizeAsync(ClaimsPrincipal user, object? resource, string policyName) =>
            Task.FromResult(AuthorizationResult.Success());
    }
}
