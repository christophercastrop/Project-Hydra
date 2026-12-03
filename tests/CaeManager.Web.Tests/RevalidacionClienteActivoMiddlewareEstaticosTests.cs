using System.Security.Claims;
using CaeManager.Application.Common;
using CaeManager.Application.Plataforma;
using CaeManager.Web.Services;
using FluentAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.StaticAssets;
using Microsoft.Extensions.Logging.Abstractions;

namespace CaeManager.Web.Tests;

/// <summary>
/// R-05 (E-04): con la cookie de selección del Workspace operativo derivado, la
/// revalidación corría también en cada asset de <c>MapStaticAssets</c> (CSS, JS,
/// fuentes, imágenes): de una a tres consultas por asset en cada carga fría, para
/// una respuesta que no lee el Tenant. Aquí se fija que un asset no revalida y que
/// cualquier otra petición —incluida una ruta con forma de asset que no lo es—
/// revalida exactamente igual que antes.
///
/// <para>
/// Instrumento: la selección lleva una sesión privilegiada que ya no revalida, la
/// vía cuya comprobación entera es <see cref="ISesionPrivilegiadaActual.RevalidarAsync"/>.
/// El doble cuenta esas llamadas y las de <see cref="ICurrentUserService"/>, que son
/// las puertas de toda consulta de <c>SigueAutorizadoAsync</c>. Los dos contextos de
/// consulta se pasan nulos a propósito: por esta vía no se tocan, y si un cambio
/// llegara a usarlos el test fallaría por la excepción, no en silencio. La
/// revalidación contra PostgreSQL real de las otras dos vías la cubren
/// <c>RevalidacionClienteActivoTests</c> (IntegrationTests, solo en CI).
/// </para>
/// </summary>
public class RevalidacionClienteActivoMiddlewareEstaticosTests
{
    private static readonly Guid Usuario = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private static readonly Guid TenantVisitado = Guid.Parse("22222222-2222-2222-2222-222222222222");

    [Theory]
    [InlineData("/css/tokens.abc123.css", "text/css,*/*;q=0.1")]
    [InlineData("/js/selector-tenant.def456.js", "*/*")]
    [InlineData("/fonts/inter.woff2", "*/*")]
    [InlineData("/favicon.svg", "image/avif,image/webp,*/*")]
    public async Task Un_recurso_estatico_no_revalida_ni_toca_la_seleccion(string ruta, string accept)
    {
        var (contexto, seleccion) = PeticionConSeleccionNoAutorizada(ruta, accept);
        contexto.SetEndpoint(EndpointDeEstatico(ruta));
        var dobles = new Dobles();

        await EjecutarAsync(contexto, seleccion, dobles);

        dobles.Consultas.Should().Be(0, "un asset de MapStaticAssets no lee el Tenant: revalidar ahí no protege nada");
        seleccion.TenantIdSeleccionado.Should().Be(TenantVisitado,
            "la selección se revalida y se retira en la siguiente petición que no sea un asset");
        CabeceraDeBorradoDeCookie(contexto).Should().BeNull();
    }

    /// <summary>
    /// La ruta la elige quien hace la petición: una con forma de asset que no sirve
    /// <c>MapStaticAssets</c> —sin endpoint o con uno de negocio— revalida como
    /// cualquier otra, y la selección no autorizada se retira en ella.
    /// </summary>
    [Theory]
    [InlineData("/algo.css", false)]
    [InlineData("/algo.css", true)]
    [InlineData("/documentos/8f3c1e2a-0000-0000-0000-000000000001/archivo.pdf", true)]
    public async Task Una_ruta_que_imita_un_estatico_sin_serlo_revalida(string ruta, bool conEndpointDeNegocio)
    {
        var (contexto, seleccion) = PeticionConSeleccionNoAutorizada(ruta, "*/*");
        if (conEndpointDeNegocio)
            contexto.SetEndpoint(new Endpoint(_ => Task.CompletedTask, new EndpointMetadataCollection(), "negocio"));
        var dobles = new Dobles();

        await EjecutarAsync(contexto, seleccion, dobles);

        dobles.RevalidacionesDeSesion.Should().Be(1);
        seleccion.TenantIdSeleccionado.Should().BeNull("la extensión de la ruta no libra de la revalidación");
    }

    /// <summary>
    /// No regresión del camino que decide el acceso: una página con la selección de
    /// un Tenant beneficiario que ya no autoriza se rechaza igual que antes —
    /// selección retirada en la misma petición, cookie borrada y aviso para la página.
    /// </summary>
    [Fact]
    public async Task Una_pagina_con_seleccion_no_autorizada_se_sigue_rechazando()
    {
        var (contexto, seleccion) = PeticionConSeleccionNoAutorizada(
            "/inicio", "text/html,application/xhtml+xml,application/xml;q=0.9,*/*;q=0.8");
        var dobles = new Dobles();

        await EjecutarAsync(contexto, seleccion, dobles);

        dobles.RevalidacionesDeSesion.Should().Be(1);
        seleccion.TenantIdSeleccionado.Should().BeNull();
        CabeceraDeBorradoDeCookie(contexto).Should().NotBeNull();
        contexto.Items[AvisoFinDeAcceso.ClaveItems].Should().Be(MotivoFinDeAcceso.VentanaDeSoporte);
    }

    /// <summary>Control positivo del doble: con la sesión viva la selección sobrevive.</summary>
    [Fact]
    public async Task Con_la_sesion_privilegiada_vigente_la_seleccion_sobrevive()
    {
        var (contexto, seleccion) = PeticionConSeleccionNoAutorizada("/inicio", "text/html");
        var dobles = new Dobles(sesionVigente: true);

        await EjecutarAsync(contexto, seleccion, dobles);

        dobles.RevalidacionesDeSesion.Should().Be(1);
        seleccion.TenantIdSeleccionado.Should().Be(TenantVisitado);
        CabeceraDeBorradoDeCookie(contexto).Should().BeNull();
    }

    private static (DefaultHttpContext, ClienteActivoSeleccionado) PeticionConSeleccionNoAutorizada(
        string ruta, string accept)
    {
        var protector = DataProtectionProvider.Create(nameof(RevalidacionClienteActivoMiddlewareEstaticosTests));
        var token = ClienteActivoSeleccionado.Proteger(
            protector, Usuario, TenantVisitado, asignacionOperacionId: null, sesionPrivilegiadaId: Guid.NewGuid());

        var contexto = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity(
                [new Claim(ClaimTypes.NameIdentifier, Usuario.ToString())], "prueba")),
        };
        contexto.Request.Path = ruta;
        contexto.Request.Headers.Accept = accept;
        contexto.Request.Headers.Cookie = $"{ClienteActivoSeleccionado.NombreCookie}={token}";

        return (contexto, new ClienteActivoSeleccionado(new HttpContextAccessorFijo(contexto), protector));
    }

    private static async Task EjecutarAsync(HttpContext contexto, ClienteActivoSeleccionado seleccion, Dobles dobles)
    {
        var siguienteFueLlamado = false;
        var middleware = new RevalidacionClienteActivoMiddleware(_ =>
        {
            siguienteFueLlamado = true;
            return Task.CompletedTask;
        });

        await middleware.InvokeAsync(
            contexto, seleccion, dobles, null!, null!, dobles,
            NullLogger<RevalidacionClienteActivoMiddleware>.Instance);

        siguienteFueLlamado.Should().BeTrue("la revalidación retira la selección, no corta la petición");
    }

    private static Endpoint EndpointDeEstatico(string ruta) =>
        new(_ => Task.CompletedTask,
            new EndpointMetadataCollection(
                new StaticAssetDescriptor { Route = ruta.TrimStart('/'), AssetPath = ruta.TrimStart('/') }),
            "asset");

    private static string? CabeceraDeBorradoDeCookie(HttpContext contexto) =>
        contexto.Response.Headers.SetCookie
            .FirstOrDefault(c => c is not null && c.Contains(ClienteActivoSeleccionado.NombreCookie));

    /// <summary>
    /// Cuenta cada puerta de consulta de <c>SigueAutorizadoAsync</c>: el usuario
    /// actual (la primera de todas las vías) y la revalidación de la sesión.
    /// </summary>
    private sealed class Dobles(bool sesionVigente = false) : ICurrentUserService, ISesionPrivilegiadaActual
    {
        public int LecturasDeUsuario { get; private set; }
        public int RevalidacionesDeSesion { get; private set; }
        public int Consultas => LecturasDeUsuario + RevalidacionesDeSesion;

        public Task<Guid?> ObtenerUsuarioActualIdAsync()
        {
            LecturasDeUsuario++;
            return Task.FromResult<Guid?>(Usuario);
        }

        public Task<SesionPrivilegiadaActiva?> RevalidarAsync(CancellationToken cancellationToken = default)
        {
            RevalidacionesDeSesion++;
            return Task.FromResult<SesionPrivilegiadaActiva?>(sesionVigente ? default(SesionPrivilegiadaActiva) : null);
        }

        public Task<SesionPrivilegiadaActiva?> ObtenerAsync(CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("la revalidación usa RevalidarAsync, no la memo de ObtenerAsync");

        public Task<string?> ObtenerRolEfectivoAsync() => Task.FromResult<string?>(null);
        public Task<string?> ObtenerRolOrigenAsync() => Task.FromResult<string?>(null);
        public Task<Guid?> ObtenerTenantOrigenIdAsync() => Task.FromResult<Guid?>(Guid.NewGuid());
        public Task<bool> TieneDobleFactorActivoAsync() => Task.FromResult(true);
    }

    private sealed class HttpContextAccessorFijo(HttpContext httpContext) : IHttpContextAccessor
    {
        public HttpContext? HttpContext
        {
            get => httpContext;
            set => throw new NotSupportedException();
        }
    }
}
