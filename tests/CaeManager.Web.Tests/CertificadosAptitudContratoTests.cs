using System.Security.Claims;
using Bunit;
using CaeManager.Application.Auditoria;
using CaeManager.Application.Inbound.ContratosAcceso.EvidenciasInbound;
using CaeManager.Application.Inbound.ContratosAcceso.Queries.ObtenerLecturaInbound;
using CaeManager.Domain.Inbound.EvidenciasInbound;
using CaeManager.Web.Features.Inbound.ContratosAcceso;
using CaeManager.Web.Features.Inbound.ContratosAcceso.Components;
using CaeManager.Web.Services;
using FluentAssertions;
using MediatR;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace CaeManager.Web.Tests;

/// <summary>
/// La lista de certificados de aptitud de la ficha del contrato y la ruta que abre su copia. La autoridad y el registro son de
/// las queries de Application (EvidenciasInboundTests); aquí, qué pide y qué enseña la web.
/// </summary>
public class CertificadosAptitudContratoTests : BunitContext
{
    private static readonly Guid Contrato = Guid.Parse("aaaaaaaa-0000-0000-0000-000000000001");
    private static readonly Guid Evidencia = Guid.Parse("bbbbbbbb-0000-0000-0000-000000000001");

    public CertificadosAptitudContratoTests()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        Services.AddLocalization();
    }

    private static EvidenciaInboundDto Dto(Guid id, string nombre, bool certificado = true, bool archivo = true,
        EstadoEvidenciaInbound estado = EstadoEvidenciaInbound.Aceptada) =>
        new(id, Contrato, Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), "Tipo", Guid.NewGuid(), nombre, "12345678Z",
            new DateOnly(2026, 11, 2), new DateOnly(2027, 11, 2), certificado, certificado ? ConclusionAptitud.NoApto : null, archivo,
            archivo ? "huella" : null, estado, null, null, Guid.NewGuid(), DateTime.UnixEpoch, Guid.NewGuid());

    private IRenderedComponent<CertificadosAptitudContrato> Panel(MediadorFalso mediador, string rol = "GestorCae")
    {
        Services.AddScoped<IMediator>(_ => mediador);
        var usuario = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Role, rol)], "prueba"));
        return Render<CertificadosAptitudContrato>(p => p
            .Add(c => c.ContratoId, Contrato)
            .AddCascadingValue(Task.FromResult(new AuthenticationState(usuario))));
    }

    [Fact]
    public async Task Lista_los_certificados_solo_al_pedirlo_y_enlaza_la_copia_de_los_que_la_tienen()
    {
        var anterior = Guid.NewGuid();
        var formacion = Guid.NewGuid();
        var mediador = new MediadorFalso((IReadOnlyList<EvidenciaInboundDto>)
        [
            Dto(Evidencia, "Ana Pérez"),
            Dto(anterior, "Luis Gil", archivo: false, estado: EstadoEvidenciaInbound.Rechazada),
            Dto(formacion, "Ana Pérez", certificado: false),
        ]);
        var cut = Panel(mediador);
        mediador.Peticiones.Should().BeEmpty("no se lee nada hasta pedirlo");

        await cut.Find("button").ClickAsync();
        cut.WaitForElement("table");

        mediador.Peticiones.Should().Equal(new ObtenerEvidenciasInboundQuery(Contrato));
        var enlace = cut.FindAll("a").Should().ContainSingle().Subject;
        enlace.GetAttribute("href").Should().Be($"/inbound/evidencias/{Evidencia}/certificado");
        enlace.GetAttribute("target").Should().Be("_blank");
        enlace.GetAttribute("aria-label").Should().Contain("Ana Pérez");
        cut.Find($"tr[data-evidencia='{Evidencia}']").TextContent.Should().Contain("Validado");
        cut.Find($"tr[data-evidencia='{anterior}']").TextContent.Should().Contain("Rechazado").And.Contain("Sin copia guardada");
        cut.FindAll($"tr[data-evidencia='{formacion}']").Should().BeEmpty();
        cut.Markup.Should().NotContain("12345678Z").And.NotContainEquivalentOf("no apto", "la conclusión solo está en el certificado");
    }

    [Theory]
    [InlineData("Consulta")]
    [InlineData("Cliente")]
    public void Sin_un_rol_que_valida_no_se_ofrece(string rol) => Panel(new MediadorFalso(null), rol).Markup.Trim().Should().BeEmpty();

    [Fact]
    public async Task Si_la_lectura_falla_o_se_niega_lo_dice_y_deja_reintentar()
    {
        var mediador = new MediadorFalso(new InvalidOperationException("fallo de prueba"));
        var cut = Panel(mediador);
        await cut.Find("button").ClickAsync();
        cut.WaitForElement("[role=alert]");

        mediador.Respuesta = null;
        await cut.Find("button").ClickAsync();
        cut.WaitForAssertion(() => mediador.Peticiones.Should().HaveCount(2));
        cut.WaitForElement("[role=alert]");

        mediador.Respuesta = (IReadOnlyList<EvidenciaInboundDto>)[];
        await cut.Find("button").ClickAsync();
        cut.WaitForElement("[role=status]").TextContent.Should().Contain("no hay certificados");
    }

    [Fact]
    public async Task La_ruta_sirve_la_copia_en_linea_sin_cache_y_con_nombre_generico()
    {
        var mediador = new MediadorFalso(new ContenidoArchivoInboundDto("%PDF-copia"u8.ToArray(), "application/pdf"));

        var contexto = await ServirAsync(mediador);

        mediador.Peticiones.Should().Equal(new ObtenerCopiaCertificadoAptitudQuery(Evidencia));
        contexto.Response.StatusCode.Should().Be(StatusCodes.Status200OK);
        ((MemoryStream)contexto.Response.Body).ToArray().Should().Equal("%PDF-copia"u8.ToArray());
        contexto.Response.Headers.ContentDisposition.ToString().Should().StartWith("inline").And.Contain("certificado-de-aptitud.pdf");
        contexto.Response.Headers.CacheControl.ToString().Should().Contain("no-store");
    }

    [Fact]
    public async Task Una_negativa_es_un_404_y_una_apertura_sin_registrar_un_403_ambas_sin_contenido()
    {
        foreach (var (respuesta, estado) in new (object?, int)[]
                 {
                     (null, StatusCodes.Status404NotFound),
                     (new AccesoDocumentoSensibleNoRegistradoException(Evidencia), StatusCodes.Status403Forbidden),
                 })
        {
            var contexto = await ServirAsync(new MediadorFalso(respuesta));

            contexto.Response.StatusCode.Should().Be(estado);
            contexto.Response.Body.Length.Should().Be(0);
            contexto.Response.Headers.ContentDisposition.ToString().Should().BeEmpty();
        }
    }

    [Fact]
    public void La_ruta_solo_admite_la_cookie_de_sesion_y_los_roles_que_validan()
    {
        var builder = WebApplication.CreateBuilder();
        builder.Services.AddSingleton<ISender>(new MediadorFalso(null));
        var app = builder.Build();
        app.MapCopiaCertificadoAptitudEndpoints();

        var endpoint = ((IEndpointRouteBuilder)app).DataSources.SelectMany(d => d.Endpoints).OfType<RouteEndpoint>().Single();

        endpoint.RoutePattern.RawText.Should().Be(CopiaCertificadoAptitudEndpoints.Plantilla);
        var autorizacion = endpoint.Metadata.GetOrderedMetadata<IAuthorizeData>().Should().ContainSingle().Subject;
        autorizacion.AuthenticationSchemes.Should().Be(IdentityConstants.ApplicationScheme);
        autorizacion.Roles.Should().Be("Administrador,DireccionCae,CoordinadorCae,GestorCae");
    }

    private static async Task<DefaultHttpContext> ServirAsync(MediadorFalso mediador)
    {
        var contexto = new DefaultHttpContext { RequestServices = new ServiceCollection().AddLogging().BuildServiceProvider() };
        contexto.Response.Body = new MemoryStream();
        var resultado = await CopiaCertificadoAptitudEndpoints.ServirAsync(
            Evidencia, contexto, mediador, NullLoggerFactory.Instance, CancellationToken.None);
        await resultado.ExecuteAsync(contexto);
        return contexto;
    }

    private sealed class MediadorFalso(object? respuesta) : IMediator
    {
        public object? Respuesta { get; set; } = respuesta;
        public List<object> Peticiones { get; } = [];

        public Task<TResponse> Send<TResponse>(IRequest<TResponse> request, CancellationToken cancellationToken = default)
        {
            Peticiones.Add(request);
            return Respuesta is Exception error ? Task.FromException<TResponse>(error) : Task.FromResult((TResponse)Respuesta!);
        }

        public Task Send<TRequest>(TRequest request, CancellationToken cancellationToken = default) where TRequest : IRequest =>
            throw new NotSupportedException();

        public Task<object?> Send(object request, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public IAsyncEnumerable<TResponse> CreateStream<TResponse>(IStreamRequest<TResponse> request, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public IAsyncEnumerable<object?> CreateStream(object request, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task Publish(object notification, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task Publish<TNotification>(TNotification notification, CancellationToken cancellationToken = default)
            where TNotification : INotification => throw new NotSupportedException();
    }
}
