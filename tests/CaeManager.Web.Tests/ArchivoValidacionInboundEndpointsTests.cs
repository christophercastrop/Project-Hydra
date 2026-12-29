using System.Security.Cryptography;
using CaeManager.Application.Common;
using CaeManager.Application.Inbound.ContratosAcceso.Queries.ObtenerLecturaInbound;
using CaeManager.Domain.Common;
using CaeManager.Web.Features.Inbound.Validacion;
using CaeManager.Web.Services;
using FluentAssertions;
using MediatR;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;

namespace CaeManager.Web.Tests;

/// <summary>
/// <c>GET /inbound/validacion/contratos/{contrato}/documentos/{documento}/archivo</c> (demo Inbound P6). Ejecuta el
/// <c>IResult</c> del manejador real detrás de <c>UseCabecerasSeguridad</c> real, como
/// <c>DocumentosEndpointsVisorInlineTests</c>. La autoridad (capacidades, cartera, autorización del Tenant TEC) es de
/// <see cref="ObtenerArchivoParaValidarInboundQuery"/> y la prueban sus tests de Application; aquí, que el endpoint pide
/// esa query y no otra, que su null es un 404 sin cuerpo ni cabeceras de archivo, que la validación apagada no lee nada y
/// que la respuesta buena lleva las cabeceras de un archivo sensible. No recorre el routing ni la autorización por rol
/// (eso, el test de metadatos de abajo).
/// </summary>
public class ArchivoValidacionInboundEndpointsTests
{
    private static readonly Guid Contrato = Guid.Parse("00000000-0000-0000-0000-0000000000c1");
    private static readonly Guid Documento = Guid.Parse("00000000-0000-0000-0000-0000000000d1");

    [Fact]
    public async Task Con_la_query_concedida_sirve_el_contenido_inline_sin_cache_ni_incrustacion_y_con_nosniff()
    {
        var mediador = new MediadorFalso(new ContenidoArchivoInboundDto("%PDF-original"u8.ToArray(), "application/pdf"));

        var contexto = await ServirAsync(mediador);

        mediador.Peticiones.Should().Equal([new ObtenerArchivoParaValidarInboundQuery(Contrato, Documento)],
            "la query Inbound de la cola, con el par de la ruta; nunca ObtenerDocumentoPorIdQuery de Outbound");
        contexto.Response.StatusCode.Should().Be(StatusCodes.Status200OK);
        contexto.Response.ContentType.Should().Be("application/pdf");
        ((MemoryStream)contexto.Response.Body).ToArray().Should().Equal("%PDF-original"u8.ToArray());
        var disposicion = contexto.Response.Headers.ContentDisposition.ToString();
        disposicion.Should().StartWith("inline").And.Contain("filename=documento.pdf").And.NotContainEquivalentOf("attachment");
        contexto.Response.Headers.CacheControl.ToString().Should().Be("no-store, no-cache, must-revalidate, private");
        contexto.Response.Headers["X-Content-Type-Options"].ToString().Should().Be("nosniff");
        contexto.Response.Headers["X-Frame-Options"].ToString().Should().Be("DENY", "solo se incrusta lo que pide el visor, no la descarga");
        contexto.Response.Headers.ContentSecurityPolicy.ToString().Should().Contain("frame-ancestors 'none'");
    }

    /// <summary>
    /// El visor recibe lo mismo que la descarga, por la misma query, y su respuesta se puede incrustar solo en el mismo origen.
    /// No anuncia ni atiende rangos: el lector de PDF del navegador pediría el archivo por trozos, y cada petición es una
    /// apertura registrada en el Tenant propietario.
    /// </summary>
    [Theory]
    [InlineData("application/pdf")]
    [InlineData("image/jpeg")]
    [InlineData("image/png")]
    public async Task Al_visor_se_le_entrega_el_archivo_entero_e_incrustable_solo_en_el_mismo_origen(string tipoMime)
    {
        var (apertura, visor) = (Guid.NewGuid(), Guid.NewGuid());
        var avisos = AvisosDe(visor);
        var mediador = new MediadorFalso(new ContenidoArchivoInboundDto([1, 2, 3], tipoMime));
        string? huellaDelVisor = null;
        _aperturas.AlEntregarAlVisor(visor, (_, huella) => huellaDelVisor = huella);

        var contexto = await ServirAsync(mediador, apertura: apertura, visor: visor, rango: "bytes=0-0");

        mediador.Peticiones.Should().Equal([new ObtenerArchivoParaValidarInboundQuery(Contrato, Documento)], "la misma lectura que la descarga, una vez");
        contexto.Response.StatusCode.Should().Be(StatusCodes.Status200OK);
        contexto.Response.ContentType.Should().Be(tipoMime);
        ((MemoryStream)contexto.Response.Body).ToArray().Should().Equal(1, 2, 3);
        contexto.Response.Headers.AcceptRanges.ToString().Should().BeEmpty();
        contexto.Response.Headers["X-Frame-Options"].ToString().Should().Be("SAMEORIGIN");
        contexto.Response.Headers.ContentSecurityPolicy.ToString().Should().Contain("frame-ancestors 'self'").And.NotContain("frame-ancestors 'none'");
        contexto.Response.Headers["X-Content-Type-Options"].ToString().Should().Be("nosniff");
        contexto.Response.Headers.CacheControl.ToString().Should().Be("no-store, no-cache, must-revalidate, private");
        contexto.Response.Headers.ContentDisposition.ToString().Should().StartWith("inline");
        var inicio = tipoMime == "application/pdf" ? EntregaAlVisor.Empezada : EntregaAlVisor.ImagenEmpezada;
        avisos.Should().Equal(inicio);
        huellaDelVisor.Should().NotBeNull().And.Be(_aperturas.HuellaPedida(Usuario, apertura, Documento), "la pantalla sabe así qué archivo enseña el visor");
        _aperturas.Visualizacion(Usuario, apertura, Documento, huellaDelVisor!).Should().BeNull();
        _aperturas.ConfirmarLectura(visor, huellaDelVisor!).Should().BeFalse();
        _aperturas.ConfirmarCargaDelMarco(visor, huellaDelVisor!);
        avisos.Should().Equal(inicio, EntregaAlVisor.Cargada);
        _aperturas.Visualizacion(Usuario, apertura, Documento, huellaDelVisor!).Should().BeNull();
        _aperturas.ConfirmarLectura(visor, new string('0', 64)).Should().BeFalse();
        _aperturas.ConfirmarLectura(Guid.NewGuid(), huellaDelVisor!).Should().BeFalse();
        _aperturas.ConfirmarLectura(visor, huellaDelVisor!).Should().BeTrue();
        _aperturas.Visualizacion(Usuario, Guid.NewGuid(), Documento, huellaDelVisor!).Should().BeNull();
        _aperturas.Visualizacion(Usuario, apertura, Documento, huellaDelVisor!).Should().NotBeNull();
        _aperturas.Visualizacion(Guid.NewGuid(), apertura, Documento, huellaDelVisor!).Should().BeNull();
        _aperturas.Visualizacion(Usuario, apertura, Guid.NewGuid(), huellaDelVisor!).Should().BeNull();
        _aperturas.Visualizacion(Usuario, apertura, Documento, new string('0', 64)).Should().BeNull();
        _aperturas.Huella(Usuario, apertura, Contrato, Documento)
            .Should().Be(Convert.ToHexString(SHA256.HashData([1, 2, 3])).ToLowerInvariant(), "la conclusión del certificado cuenta con lo que enseña el visor");
    }

    [Theory]
    [InlineData("text/html")]
    [InlineData("image/svg+xml")]
    [InlineData("application/xhtml+xml")]
    [InlineData("text/xml")]
    [InlineData("application/octet-stream")]
    public async Task Un_tipo_que_no_se_incrusta_no_le_llega_al_visor_y_se_sigue_pudiendo_descargar(string tipoMime)
    {
        var (apertura, visor) = (Guid.NewGuid(), Guid.NewGuid());
        var avisos = AvisosDe(visor);
        MediadorFalso Mediador() => new(new ContenidoArchivoInboundDto([1, 2, 3], tipoMime));

        var alVisor = await ServirAsync(Mediador(), apertura: apertura, visor: visor);

        alVisor.Response.StatusCode.Should().Be(StatusCodes.Status415UnsupportedMediaType);
        ((MemoryStream)alVisor.Response.Body).Length.Should().Be(0);
        NoSeIncrusta(alVisor);
        avisos.Should().Equal(EntregaAlVisor.NoSeIncrusta);
        _aperturas.Huella(Usuario, apertura, Contrato, Documento).Should().BeNull("no se ha entregado nada");

        var descarga = await ServirAsync(Mediador(), apertura: apertura);
        ((MemoryStream)descarga.Response.Body).ToArray().Should().Equal(1, 2, 3);
        NoSeIncrusta(descarga);
    }

    /// <summary>Con el middleware que en Program.cs convierte un error sin cuerpo en la página de «no encontrado» (control: otra ruta).</summary>
    [Fact]
    public async Task El_415_del_visor_llega_vacio_y_no_como_la_pagina_de_no_encontrado()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        await using var app = builder.Build();
        app.UseStatusCodePagesWithReExecute("/not-found", createScopeForStatusCodePages: true);
        app.MapGet("/not-found", () => "PAGINA-NOT-FOUND");
        app.MapGet("/archivo", (Delegate)((HttpContext contexto) => ArchivoValidacionInboundEndpoints.ServirAsync(
            Contrato, Documento, contexto, new MediadorFalso(new ContenidoArchivoInboundDto([1, 2, 3], "text/html")),
            Options.Create(new OpcionesValidacionInbound { Habilitado = true }), NullLoggerFactory.Instance, _aperturas, new UsuarioFijo(), new MedidorDelVisor(),
            CancellationToken.None, Guid.NewGuid(), Guid.NewGuid())));
        await app.StartAsync();
        try
        {
            using var cliente = new HttpClient { BaseAddress = new Uri(app.Urls.First()) };

            using var respuesta = await cliente.GetAsync("/archivo");
            using var control = await cliente.GetAsync("/otra-ruta");

            ((int)respuesta.StatusCode).Should().Be(StatusCodes.Status415UnsupportedMediaType);
            (await respuesta.Content.ReadAsStringAsync()).Should().BeEmpty();
            (await control.Content.ReadAsStringAsync()).Should().Be("PAGINA-NOT-FOUND");
        }
        finally
        {
            await app.StopAsync();
        }
    }

    public static TheoryData<string, int> Negativas => new()
    {
        { "sin acceso", StatusCodes.Status404NotFound },
        { "apagada", StatusCodes.Status404NotFound },
        { "sin contexto firmado", StatusCodes.Status403Forbidden },
        { "base caída", StatusCodes.Status503ServiceUnavailable },
    };

    /// <summary>Pedirlo desde el visor no cambia ninguna negativa: ni el código, ni las cabeceras, ni un byte, ni un aviso que la distinga.</summary>
    [Theory]
    [MemberData(nameof(Negativas))]
    public async Task Una_negativa_es_la_misma_para_el_visor_que_para_la_descarga_y_no_se_incrusta(string caso, int estado)
    {
        var visor = Guid.NewGuid();
        var avisos = AvisosDe(visor);
        MediadorFalso Mediador() => new(caso switch
        {
            "sin contexto firmado" => new PostgresException("sin contexto", "ERROR", "ERROR", "42501"),
            "base caída" => new PostgresException("sin conexiones", "FATAL", "FATAL", "53300"),
            "apagada" => new ContenidoArchivoInboundDto([1], "application/pdf"),
            _ => null,
        });

        var descarga = await ServirAsync(Mediador(), habilitado: caso != "apagada", apertura: Guid.NewGuid());
        var alVisor = await ServirAsync(Mediador(), habilitado: caso != "apagada", apertura: Guid.NewGuid(), visor: visor);

        alVisor.Response.StatusCode.Should().Be(estado).And.Be(descarga.Response.StatusCode);
        ((MemoryStream)alVisor.Response.Body).Length.Should().Be(0);
        NoSeIncrusta(alVisor);
        alVisor.Response.Headers.Select(h => (h.Key, h.Value.ToString())).Should().BeEquivalentTo(descarga.Response.Headers.Select(h => (h.Key, h.Value.ToString())));
        avisos.Should().BeEmpty();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Si_la_entrega_se_corta_el_visor_lo_sabe(bool avisaLaPeticion)
    {
        var (apertura, visor) = (Guid.NewGuid(), Guid.NewGuid());
        var avisos = AvisosDe(visor);
        var avisosDeOtro = AvisosDe(Guid.NewGuid());

        await CortarAsync(new(new ContenidoArchivoInboundDto([1, 2, 3], "application/pdf")), apertura, avisaLaPeticion, visor);

        avisos.Should().Equal(EntregaAlVisor.Empezada, EntregaAlVisor.Cortada);
        avisosDeOtro.Should().BeEmpty();
        _aperturas.Huella(Usuario, apertura, Contrato, Documento).Should().BeNull();
        var huella = _aperturas.HuellaPedida(Usuario, apertura, Documento)!;
        huella.Should().NotBeNull();
        _aperturas.ConfirmarCargaDelMarco(visor, huella);
        _aperturas.ConfirmarLectura(visor, huella).Should().BeFalse();
        _aperturas.Visualizacion(Usuario, apertura, Documento, huella).Should().BeNull();
    }

    private List<EntregaAlVisor> AvisosDe(Guid visor)
    {
        var avisos = new List<EntregaAlVisor>();
        _aperturas.AlEntregarAlVisor(visor, (entrega, _) => avisos.Add(entrega));
        return avisos;
    }

    private static void NoSeIncrusta(HttpContext contexto)
    {
        contexto.Response.Headers["X-Frame-Options"].ToString().Should().Be("DENY");
        contexto.Response.Headers.ContentSecurityPolicy.ToString().Should().Contain("frame-ancestors 'none'");
        contexto.Response.Headers["X-Content-Type-Options"].ToString().Should().Be("nosniff");
    }

    [Fact]
    public async Task Un_tipo_desconocido_viaja_como_octet_stream_y_sin_extension()
    {
        var contexto = await ServirAsync(new MediadorFalso(new ContenidoArchivoInboundDto([1, 2], "application/octet-stream")));

        contexto.Response.ContentType.Should().Be("application/octet-stream");
        var disposicion = contexto.Response.Headers.ContentDisposition.ToString();
        disposicion.Should().StartWith("inline").And.Contain("filename=documento").And.NotContain("documento.");
    }

    /// <summary>
    /// Toda negativa de la query (sin ValidarInbound o LeerInbound, fuera de cartera, Documento no autorizado, revocado,
    /// sustituido, de un tipo de salud sin marca o de otro Tenant TCE) llega aquí como null: un 404 que no se distingue. Este
    /// arnés no monta <c>UseStatusCodePagesWithReExecute</c>: en la aplicación, ese 404 lleva la página genérica de «no
    /// encontrado», la misma para toda negativa; lo que se prueba aquí es que no sale ningún byte del archivo.
    /// </summary>
    [Fact]
    public async Task Una_negativa_de_la_query_es_un_404_sin_cuerpo_ni_cabeceras_de_archivo()
    {
        var contexto = await ServirAsync(new MediadorFalso(null));

        contexto.Response.StatusCode.Should().Be(StatusCodes.Status404NotFound);
        ((MemoryStream)contexto.Response.Body).Length.Should().Be(0);
        contexto.Response.Headers.ContentDisposition.ToString().Should().BeEmpty();
    }

    [Fact]
    public async Task Con_la_validacion_apagada_es_un_404_y_no_se_pide_nada()
    {
        var mediador = new MediadorFalso(new ContenidoArchivoInboundDto([1], "application/pdf"));

        var contexto = await ServirAsync(mediador, habilitado: false);

        contexto.Response.StatusCode.Should().Be(StatusCodes.Status404NotFound);
        mediador.Peticiones.Should().BeEmpty("apagada no hay lectura entre Tenants ni traza en el Tenant TEC");
    }

    [Fact]
    public async Task Sin_contexto_firmado_responde_403_sin_cuerpo_como_Outbound()
    {
        var contexto = await ServirAsync(new MediadorFalso(new PostgresException("sin contexto", "ERROR", "ERROR", "42501")));

        contexto.Response.StatusCode.Should().Be(StatusCodes.Status403Forbidden);
        ((MemoryStream)contexto.Response.Body).Length.Should().Be(0);
    }

    [Fact]
    public void La_ruta_es_la_de_Inbound_y_solo_admite_la_cookie_de_sesion_y_los_roles_de_la_pantalla_de_validacion()
    {
        // Con ISender registrado, como en la aplicación: sin él, el enlace de parámetros lo tomaría por el cuerpo.
        var builder = WebApplication.CreateBuilder();
        builder.Services.AddSingleton<ISender>(new MediadorFalso(null));
        var app = builder.Build();
        app.MapArchivoValidacionInboundEndpoints();

        var endpoint = ((IEndpointRouteBuilder)app).DataSources.SelectMany(d => d.Endpoints).OfType<RouteEndpoint>().Single();

        endpoint.RoutePattern.RawText.Should().Be(ArchivoValidacionInboundEndpoints.Plantilla);
        ArchivoValidacionInboundEndpoints.Ruta(Contrato, Documento)
            .Should().Be($"/inbound/validacion/contratos/{Contrato}/documentos/{Documento}/archivo");
        var autorizacion = endpoint.Metadata.GetOrderedMetadata<IAuthorizeData>().Should().ContainSingle().Subject;
        autorizacion.AuthenticationSchemes.Should().Be(IdentityConstants.ApplicationScheme);
        autorizacion.Roles.Should().Be("Administrador,DireccionCae,CoordinadorCae,GestorCae");
        endpoint.Metadata.Should().NotContain(m => m is IAllowAnonymous);
    }

    [Fact]
    public async Task Solo_lo_que_se_sirve_anota_su_huella_para_ese_usuario_apertura_y_documento()
    {
        var apertura = Guid.NewGuid();
        var contenido = "%PDF-certificado"u8.ToArray();

        await ServirAsync(new MediadorFalso(null), apertura: apertura);
        _aperturas.Huella(Usuario, apertura, Contrato, Documento).Should().BeNull("una negativa no es una apertura");
        await ServirAsync(new MediadorFalso(new ContenidoArchivoInboundDto(contenido, "application/pdf")));
        await ServirAsync(new MediadorFalso(new ContenidoArchivoInboundDto(contenido, "application/pdf")), apertura: apertura);

        _aperturas.Huella(Usuario, apertura, Contrato, Documento).Should().Be(Convert.ToHexString(SHA256.HashData(contenido)).ToLowerInvariant());
        _aperturas.Huella(Guid.NewGuid(), apertura, Contrato, Documento).Should().BeNull();
        _aperturas.Huella(Usuario, Guid.NewGuid(), Contrato, Documento).Should().BeNull();
        _aperturas.Huella(Usuario, apertura, Guid.NewGuid(), Documento).Should().BeNull();
        _aperturas.Huella(Usuario, apertura, Contrato, Guid.NewGuid()).Should().BeNull();

        // Vale la última: si el archivo cambia y se vuelve a descargar, cuenta lo que se descargó después.
        await ServirAsync(new MediadorFalso(new ContenidoArchivoInboundDto([1, 2], "application/pdf")), apertura: apertura);
        _aperturas.Huella(Usuario, apertura, Contrato, Documento).Should().Be(Convert.ToHexString(SHA256.HashData([1, 2])).ToLowerInvariant());
    }

    /// <summary>
    /// Una descarga cortada se queda en el registro de accesos (la apertura ya se pidió), pero no deja apto para validar ni el
    /// archivo nuevo ni el anterior. Si el cortado es el mismo que ya se descargó entero, ese sigue valiendo.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Una_descarga_cortada_no_anota_el_archivo_nuevo_y_olvida_el_anterior(bool avisaLaPeticion)
    {
        var apertura = Guid.NewGuid();
        MediadorFalso Con(byte[] contenido) => new(new ContenidoArchivoInboundDto(contenido, "application/pdf"));
        byte[] a = [1, 2, 3], b = [4, 5, 6];
        var huellaDeA = Convert.ToHexString(SHA256.HashData(a)).ToLowerInvariant();
        await ServirAsync(Con(a), apertura: apertura);

        await CortarAsync(Con(a), apertura, avisaLaPeticion);
        _aperturas.Huella(Usuario, apertura, Contrato, Documento).Should().Be(huellaDeA, "es el mismo archivo, ya entregado entero");

        var cortado = Con(b);
        await CortarAsync(cortado, apertura, avisaLaPeticion);
        cortado.Peticiones.Should().ContainSingle("la apertura se pide y se registra igual");
        _aperturas.Huella(Usuario, apertura, Contrato, Documento).Should().BeNull();

        await ServirAsync(Con(b), apertura: apertura);
        _aperturas.Huella(Usuario, apertura, Contrato, Documento).Should().Be(Convert.ToHexString(SHA256.HashData(b)).ToLowerInvariant());
    }

    // ── Andamiaje ─────────────────────────────────────────────────────────

    private async Task CortarAsync(MediadorFalso mediador, Guid apertura, bool avisaLaPeticion, Guid? visor = null)
    {
        using var corte = new CancellationTokenSource();
        var cuerpo = new CuerpoCortado(avisaLaPeticion ? corte : null);
        if (avisaLaPeticion)
            await ServirAsync(mediador, apertura: apertura, cuerpo: cuerpo, abortada: corte.Token, visor: visor);
        else
            await FluentActions.Awaiting(() => ServirAsync(mediador, apertura: apertura, cuerpo: cuerpo, visor: visor)).Should().ThrowAsync<IOException>();
    }

    /// <summary>Se corta al escribir: como Kestrel (cancela la petición) o con un error de escritura.</summary>
    private sealed class CuerpoCortado(CancellationTokenSource? corte) : MemoryStream
    {
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (corte is null)
                return ValueTask.FromException(new IOException("conexión cortada"));
            corte.Cancel();
            return ValueTask.FromException(new OperationCanceledException(corte.Token));
        }

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
    }

    private static readonly Guid Usuario = Guid.Parse("00000000-0000-0000-0000-0000000000a1");
    private readonly AperturasValidacionInbound _aperturas = new();

    private sealed class MedidorDelVisor : IMedidorPaginasPdf
    {
        public Task<Result<IReadOnlyList<TamanoPaginaPdf>>> MedirAsync(byte[] contenidoPdf, CancellationToken cancellationToken = default) =>
            Task.FromResult(Result.Exito<IReadOnlyList<TamanoPaginaPdf>>([new(100, 100)]));
    }

    private sealed class UsuarioFijo : ICurrentUserService
    {
        public Task<Guid?> ObtenerUsuarioActualIdAsync() => Task.FromResult<Guid?>(Usuario);
        public Task<string?> ObtenerRolEfectivoAsync() => Task.FromResult<string?>("GestorCae");
        public Task<string?> ObtenerRolOrigenAsync() => Task.FromResult<string?>("GestorCae");
        public Task<Guid?> ObtenerTenantOrigenIdAsync() => Task.FromResult<Guid?>(Guid.Empty);
        public Task<bool> TieneDobleFactorActivoAsync() => Task.FromResult(true);
    }

    private async Task<DefaultHttpContext> ServirAsync(MediadorFalso mediador, bool habilitado = true, Guid? apertura = null,
        Stream? cuerpo = null, CancellationToken abortada = default, Guid? visor = null, string? rango = null)
    {
        var servicios = new ServiceCollection().AddLogging().BuildServiceProvider();
        var app = new ApplicationBuilder(servicios);
        app.UseCabecerasSeguridad();
        app.Run(async contexto =>
        {
            var resultado = await ArchivoValidacionInboundEndpoints.ServirAsync(
                Contrato, Documento, contexto, mediador, Options.Create(new OpcionesValidacionInbound { Habilitado = habilitado }),
                NullLoggerFactory.Instance, _aperturas, new UsuarioFijo(), new MedidorDelVisor(), CancellationToken.None, apertura, visor);
            await resultado.ExecuteAsync(contexto);
        });
        var pipeline = app.Build();

        var contexto = new DefaultHttpContext { RequestServices = servicios };
        contexto.Response.Body = cuerpo ?? new MemoryStream();
        contexto.RequestAborted = abortada;
        if (rango is not null) contexto.Request.Headers.Range = rango;
        await pipeline(contexto);
        return contexto;
    }

    /// <summary>Responde lo que se le da (o lanza, si es una excepción) y anota cada petición.</summary>
    private sealed class MediadorFalso(object? respuesta) : ISender
    {
        public List<object> Peticiones { get; } = [];

        public Task<TResponse> Send<TResponse>(IRequest<TResponse> request, CancellationToken cancellationToken = default)
        {
            Peticiones.Add(request);
            return respuesta is Exception error ? Task.FromException<TResponse>(error) : Task.FromResult((TResponse)respuesta!);
        }

        public Task Send<TRequest>(TRequest request, CancellationToken cancellationToken = default) where TRequest : IRequest =>
            throw new NotSupportedException();

        public Task<object?> Send(object request, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public IAsyncEnumerable<TResponse> CreateStream<TResponse>(IStreamRequest<TResponse> request, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public IAsyncEnumerable<object?> CreateStream(object request, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }
}
