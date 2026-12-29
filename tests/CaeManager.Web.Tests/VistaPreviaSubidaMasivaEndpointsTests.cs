using System.Text;
using CaeManager.Application.Common;
using CaeManager.Web.Documentos;
using CaeManager.Web.Features.Documentos;
using CaeManager.Web.Services;
using FluentAssertions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace CaeManager.Web.Tests;

/// <summary>
/// El visor de la Subida múltiple pide su PDF por <c>"/documentos/subida-masiva/vista-previa/{vale}"</c>. Con el middleware de
/// cabeceras real: la política de la aplicación no admite un marco con el contenido en su propia dirección, así que el PDF sale
/// del mismo origen, y solo para quien lo subió.
/// </summary>
public sealed class VistaPreviaSubidaMasivaEndpointsTests : IDisposable
{
    private static readonly byte[] Pdf = Encoding.ASCII.GetBytes("%PDF-1.7 contenido de prueba");
    private static readonly Guid QuienSube = Guid.NewGuid();

    private readonly string _directorio = Path.Combine(Path.GetTempPath(), "talveg-vista-previa-tests", Guid.NewGuid().ToString("N"));
    private readonly CuotaSubidaMasiva _cuota;
    private readonly AlmacenTemporalSubidaMasiva _almacen;
    private readonly VistasPreviasSubidaMasiva _vistas = new();

    public VistaPreviaSubidaMasivaEndpointsTests()
    {
        _cuota = new CuotaSubidaMasiva(Options.Create(new OpcionesSubidaMasiva { DirectorioTemporal = _directorio }));
        _almacen = _cuota.CrearAlmacen(Guid.NewGuid());
    }

    public void Dispose()
    {
        _almacen.Dispose();
        _cuota.Dispose();
        if (Directory.Exists(_directorio))
            Directory.Delete(_directorio, recursive: true);
    }

    [Fact]
    public async Task Quien_lo_subio_recibe_el_PDF_en_linea_incrustable_solo_en_el_mismo_origen_y_sin_cache()
    {
        var vale = _vistas.Publicar(QuienSube, _almacen, await _almacen.GuardarAsync(Pdf));

        var (contexto, cuerpo) = await PedirAsync(vale, QuienSube);

        contexto.Response.StatusCode.Should().Be(StatusCodes.Status200OK);
        contexto.Response.ContentType.Should().Be("application/pdf");
        cuerpo.Should().Equal(Pdf);
        contexto.Response.Headers.ContentDisposition.ToString().Should().Be("inline");
        contexto.Response.Headers.CacheControl.ToString().Should().Contain("no-store");
        contexto.Response.Headers["X-Frame-Options"].ToString().Should().Be("SAMEORIGIN");
        contexto.Response.Headers["Content-Security-Policy"].ToString().Should().EndWith("; frame-ancestors 'self'");
    }

    [Fact]
    public async Task El_visor_puede_pedir_el_PDF_varias_veces_y_por_rangos()
    {
        var vale = _vistas.Publicar(QuienSube, _almacen, await _almacen.GuardarAsync(Pdf));

        await PedirAsync(vale, QuienSube);
        var (contexto, cuerpo) = await PedirAsync(vale, QuienSube, rango: "bytes=0-3");

        contexto.Response.StatusCode.Should().Be(StatusCodes.Status206PartialContent);
        cuerpo.Should().Equal(Pdf[..4]);
    }

    public static TheoryData<string> Rechazos => new() { "otra persona", "sin persona", "inventado", "retirado", "archivo borrado", "pantalla cerrada" };

    /// <summary>Todos los rechazos son iguales: no dicen si el vale existió ni de quién era.</summary>
    [Theory]
    [MemberData(nameof(Rechazos))]
    public async Task Sin_un_vale_propio_y_vigente_no_sale_ni_un_byte(string caso)
    {
        var archivo = await _almacen.GuardarAsync(Pdf);
        var vale = _vistas.Publicar(QuienSube, _almacen, archivo);
        (await PedirAsync(vale, QuienSube)).Contexto.Response.StatusCode.Should().Be(StatusCodes.Status200OK, "control: el vale servía");

        Guid? quien = QuienSube;
        switch (caso)
        {
            case "otra persona": quien = Guid.NewGuid(); break;
            case "sin persona": quien = null; break;
            case "inventado": vale = new string('A', vale.Length); break;
            case "retirado": _vistas.Retirar(vale); break;
            case "archivo borrado": _almacen.Eliminar(archivo); break;
            case "pantalla cerrada": _almacen.Dispose(); break;
        }

        var (contexto, cuerpo) = await PedirAsync(vale, quien);

        contexto.Response.StatusCode.Should().Be(StatusCodes.Status404NotFound);
        cuerpo.Should().BeEmpty();
        contexto.Response.Headers.ContentDisposition.ToString().Should().BeEmpty();
        contexto.Response.Headers["X-Frame-Options"].ToString().Should().Be("SAMEORIGIN", "el marco queda en blanco, sin la página de error del navegador");
    }

    [Fact]
    public async Task Los_vales_son_al_azar_y_distintos_aunque_el_archivo_sea_el_mismo()
    {
        var archivo = await _almacen.GuardarAsync(Pdf);

        var vales = Enumerable.Range(0, 50).Select(_ => _vistas.Publicar(QuienSube, _almacen, archivo)).ToList();

        vales.Should().OnlyHaveUniqueItems().And.AllSatisfy(v => v.Should().HaveLength(64, "256 bits en hexadecimal"));
    }

    [Fact]
    public async Task La_ruta_solo_admite_la_cookie_de_sesion()
    {
        var constructor = WebApplication.CreateSlimBuilder();
        constructor.Services.AddSingleton(_vistas);
        constructor.Services.AddScoped<ICurrentUserService>(_ => new Usuario(null));
        await using var aplicacion = constructor.Build();
        aplicacion.MapVistaPreviaSubidaMasivaEndpoints();

        var ruta = ((IEndpointRouteBuilder)aplicacion).DataSources.SelectMany(d => d.Endpoints).OfType<RouteEndpoint>().Should().ContainSingle().Subject;

        ruta.RoutePattern.RawText.Should().Be(VistaPreviaSubidaMasivaEndpoints.Ruta);
        ruta.Metadata.GetOrderedMetadata<IAuthorizeData>().Should().ContainSingle()
            .Which.AuthenticationSchemes.Should().Be(IdentityConstants.ApplicationScheme);
        ruta.Metadata.GetMetadata<IAllowAnonymous>().Should().BeNull();
    }

    private async Task<(HttpContext Contexto, byte[] Cuerpo)> PedirAsync(string vale, Guid? usuarioId, string? rango = null)
    {
        var servicios = new ServiceCollection().AddLogging().BuildServiceProvider();
        using var cuerpo = new MemoryStream();
        var contexto = new DefaultHttpContext { RequestServices = servicios };
        contexto.Request.Method = HttpMethods.Get;
        contexto.Response.Body = cuerpo;
        if (rango is not null)
            contexto.Request.Headers.Range = rango;

        var tuberia = new ApplicationBuilder(servicios);
        tuberia.UseCabecerasSeguridad();
        tuberia.Run(async c => await (await VistaPreviaSubidaMasivaEndpoints.ServirAsync(vale, c, _vistas, new Usuario(usuarioId))).ExecuteAsync(c));
        await tuberia.Build()(contexto);
        return (contexto, cuerpo.ToArray());
    }

    private sealed class Usuario(Guid? id) : ICurrentUserService
    {
        public Task<Guid?> ObtenerUsuarioActualIdAsync() => Task.FromResult(id);
        public Task<string?> ObtenerRolOrigenAsync() => Task.FromResult<string?>(null);
        public Task<string?> ObtenerRolEfectivoAsync() => Task.FromResult<string?>(null);
        public Task<Guid?> ObtenerTenantOrigenIdAsync() => Task.FromResult<Guid?>(null);
        public Task<bool> TieneDobleFactorActivoAsync() => Task.FromResult(false);
    }
}
