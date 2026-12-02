using System.Net;
using System.Security.Claims;
using CaeManager.Application.Common;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.ContratosAcceso.Commands.ImportarEmpresasContratistas;
using CaeManager.Domain.Common;
using CaeManager.Infrastructure.Identity;
using CaeManager.Infrastructure.Importacion;
using CaeManager.Infrastructure.Inbound.Importacion;
using CaeManager.Web.Features.Inbound.ContratosAcceso;
using CaeManager.Web.Features.Inbound.ContratosAcceso.Recursos;
using ClosedXML.Excel;
using FluentAssertions;
using MediatR;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Http.Metadata;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Options;
using Xunit;

namespace CaeManager.Web.Tests.Inbound.ContratosAcceso;

/// <summary>
/// Importación masiva de Empresas contratistas desde un .xlsx (IN-34, parte 2): qué filas saca el lector y con qué número, cuándo
/// rechaza el fichero entero, y los controles de la frontera del endpoint (roles de escritura, antifalsificación, límite de
/// frecuencia, tope del cuerpo, huecos por Tenant propietario) con las respuestas de cada desenlace del comando.
/// </summary>
public class ImportacionEmpresasContratistasTests
{
    private const string CifLibre = "B10380186";

    private static MemoryStream Libro(Action<IXLWorksheet> rellenar)
    {
        using var libro = new XLWorkbook();
        rellenar(libro.Worksheets.Add("Empresas"));
        var memoria = new MemoryStream();
        libro.SaveAs(memoria);
        memoria.Position = 0;
        return memoria;
    }

    // --- Lector ---

    [Fact]
    public void Lee_las_filas_con_su_numero_reconoce_la_cabecera_en_cualquier_orden_y_solo_salta_las_filas_sin_datos()
    {
        using var archivo = Libro(hoja =>
        {
            hoja.Cell(1, 1).Value = "Notas";
            hoja.Cell(1, 2).Value = "  RAZON   social ";
            hoja.Cell(1, 3).Value = "CIF / NIF";
            hoja.Cell(2, 2).Value = "Montajes Moncayo S.L.";
            hoja.Cell(2, 3).Value = $" {CifLibre} ";
            hoja.Cell(3, 1).Value = "solo una nota, sin datos en las dos columnas";
            hoja.Cell(5, 3).Value = "B10380194";
            hoja.Cell(6, 2).Value = new string('x', 5_000);
        });

        var filas = new ClosedXmlLectorEmpresasContratistas().Leer(archivo);

        filas.Should().Equal(
            new FilaEmpresaContratistaAImportar(2, CifLibre, "Montajes Moncayo S.L."),
            new FilaEmpresaContratistaAImportar(5, "B10380194", null),
            new FilaEmpresaContratistaAImportar(6, null, new string('x', ClosedXmlLectorEmpresasContratistas.TopeCaracteresPorCelda)));
    }

    [Fact]
    public void Un_fichero_sin_las_dos_columnas_se_rechaza_entero()
    {
        using var archivo = Libro(hoja =>
        {
            hoja.Cell(1, 1).Value = "CIF";
            hoja.Cell(1, 2).Value = "Nombre";
            hoja.Cell(2, 1).Value = CifLibre;
        });

        var leer = () => new ClosedXmlLectorEmpresasContratistas().Leer(archivo);

        leer.Should().Throw<ArchivoRechazadoException>().WithMessage("*«CIF» y «Razón social»*");
    }

    [Fact]
    public void Mas_filas_que_el_tope_de_la_importacion_rechazan_el_fichero_entero()
    {
        using var archivo = Libro(hoja =>
        {
            hoja.Cell(1, 1).Value = "CIF";
            hoja.Cell(1, 2).Value = "Razón social";
            for (var fila = 2; fila <= ImportarEmpresasContratistasCommand.MaximoFilas + 2; fila++)
                hoja.Cell(fila, 1).Value = CifLibre;
        });

        var leer = () => new ClosedXmlLectorEmpresasContratistas().Leer(archivo);

        leer.Should().Throw<ArchivoRechazadoException>().WithMessage("*1000 filas*");
    }

    [Fact]
    public void Un_fichero_que_no_es_un_xlsx_lo_rechaza_la_inspeccion_antes_de_abrirlo()
    {
        using var archivo = new MemoryStream("CIF;Razón social"u8.ToArray());

        var leer = () => new ClosedXmlLectorEmpresasContratistas().Leer(archivo);

        leer.Should().Throw<ArchivoRechazadoException>();
    }

    // --- Endpoint: metadatos ---

    [Theory]
    [InlineData(Roles.Administrador, true)]
    [InlineData(Roles.DireccionCae, true)]
    [InlineData(Roles.CoordinadorCae, true)]
    [InlineData(Roles.GestorCae, true)]
    [InlineData(Roles.Consulta, false)]
    [InlineData(Roles.ControlAcceso, false)]
    [InlineData(Roles.Cliente, false)]
    public async Task El_endpoint_exige_un_rol_de_escritura_el_token_antifalsificacion_el_limite_y_el_tope_del_cuerpo(string rol, bool admitido)
    {
        var builder = WebApplication.CreateBuilder();
        builder.Services.AddSingleton<IMediator>(new MediadorFalso(_ => throw new InvalidOperationException()));
        builder.Services.AddSingleton<ILectorEmpresasContratistasXlsx>(new ClosedXmlLectorEmpresasContratistas());
        builder.Services.AddSingleton<ITenantActual>(new TenantFijo(Guid.NewGuid()));
        builder.Services.AddSingleton(Limitador());
        builder.Services.AddSingleton<IStringLocalizer<TextosImportacionEmpresasContratistas>>(new TextosQueDevuelvenLaClave());
        await using var app = builder.Build();
        app.MapImportacionEmpresasContratistasEndpoints();
        var endpoint = ((IEndpointRouteBuilder)app).DataSources.SelectMany(d => d.Endpoints).OfType<RouteEndpoint>()
            .Should().ContainSingle().Subject;
        var autorizacion = new ServiceCollection().AddLogging().AddAuthorizationCore().BuildServiceProvider()
            .GetRequiredService<IAuthorizationService>();
        var usuario = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Role, rol)], "Prueba"));

        endpoint.RoutePattern.RawText.Should().Be(ImportacionEmpresasContratistasEndpoints.Ruta);
        endpoint.Metadata.GetMetadata<IHttpMethodMetadata>()!.HttpMethods.Should().Equal("POST");
        var politica = endpoint.Metadata.GetOrderedMetadata<AuthorizationPolicy>().Should().ContainSingle().Subject;
        (await autorizacion.AuthorizeAsync(usuario, null, politica)).Succeeded.Should().Be(admitido);
        endpoint.Metadata.Should().NotContain(m => m is IAllowAnonymous);
        endpoint.Metadata.GetMetadata<IAntiforgeryMetadata>().Should().NotBeNull()
            .And.Subject.As<IAntiforgeryMetadata>().RequiresValidation.Should().BeTrue();
        endpoint.Metadata.GetMetadata<EnableRateLimitingAttribute>()!.PolicyName
            .Should().Be(ImportacionEmpresasContratistasEndpoints.PoliticaLimite);
        endpoint.Metadata.GetMetadata<IRequestSizeLimitMetadata>()!.MaxRequestBodySize
            .Should().Be(ImportacionEmpresasContratistasEndpoints.TamanoMaximoCuerpo);
    }

    [Fact]
    public void El_limite_de_frecuencia_reparte_por_usuario_y_sin_usuario_por_IP()
    {
        static HttpContext Contexto(string? usuario, string ip)
        {
            var contexto = new DefaultHttpContext();
            contexto.Connection.RemoteIpAddress = IPAddress.Parse(ip);
            if (usuario is not null)
                contexto.User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, usuario)], "Prueba"));
            return contexto;
        }

        var mismoUsuarioOtraIp = ImportacionEmpresasContratistasEndpoints.Particion(Contexto("u1", "10.0.0.2"), 5).PartitionKey;
        ImportacionEmpresasContratistasEndpoints.Particion(Contexto("u1", "10.0.0.1"), 5).PartitionKey.Should().Be(mismoUsuarioOtraIp);
        ImportacionEmpresasContratistasEndpoints.Particion(Contexto("u2", "10.0.0.1"), 5).PartitionKey.Should().NotBe(mismoUsuarioOtraIp);
        ImportacionEmpresasContratistasEndpoints.Particion(Contexto(null, "10.0.0.1"), 5).PartitionKey.Should().Contain("10.0.0.1");
    }

    // --- Endpoint: desenlaces ---

    private static LimitadorAnalisisImportacion Limitador() =>
        new(Options.Create(new OpcionesLimitesImportacion { AnalisisConcurrentes = 1, EsperaSegundos = 0 }));

    private static IFormFile Fichero(Stream contenido) => new FormFile(contenido, 0, contenido.Length, "archivo", "empresas.xlsx");

    private static MemoryStream LibroValido() => Libro(hoja =>
    {
        hoja.Cell(1, 1).Value = "CIF";
        hoja.Cell(1, 2).Value = "Razón social";
        hoja.Cell(2, 1).Value = CifLibre;
        hoja.Cell(2, 2).Value = "Montajes Moncayo S.L.";
    });

    private static Task<IResult> ImportarAsync(IFormFile archivo, MediadorFalso mediador, LimitadorAnalisisImportacion? limitador = null) =>
        ImportacionEmpresasContratistasEndpoints.ImportarAsync(
            archivo, new ClosedXmlLectorEmpresasContratistas(), mediador, new TenantFijo(Guid.NewGuid()),
            limitador ?? Limitador(), new TextosQueDevuelvenLaClave(), CancellationToken.None);

    [Fact]
    public async Task Devuelve_el_informe_del_comando_con_las_filas_leidas()
    {
        var informe = new InformeImportacionEmpresasContratistas(
            [new FilaImportadaEmpresaContratista(2, CifLibre, ResultadoFilaEmpresaContratista.Creada, Guid.NewGuid(), null)]);
        ImportarEmpresasContratistasCommand? enviado = null;
        var mediador = new MediadorFalso(peticion =>
        {
            enviado = (ImportarEmpresasContratistasCommand)peticion;
            return Result.Exito(informe);
        });
        using var archivo = LibroValido();

        var respuesta = await ImportarAsync(Fichero(archivo), mediador);

        respuesta.Should().BeOfType<Ok<InformeImportacionEmpresasContratistas>>().Which.Value.Should().BeSameAs(informe);
        enviado!.Filas.Should().Equal(new FilaEmpresaContratistaAImportar(2, CifLibre, "Montajes Moncayo S.L."));
    }

    [Fact]
    public async Task Sin_la_capacidad_de_gestionar_Inbound_responde_403()
    {
        var mediador = new MediadorFalso(_ => Result.Fallo<InformeImportacionEmpresasContratistas>(AutorizacionInboundErrores.SinCapacidad));
        using var archivo = LibroValido();

        var respuesta = await ImportarAsync(Fichero(archivo), mediador);

        respuesta.Should().BeOfType<ProblemHttpResult>().Which.StatusCode.Should().Be(StatusCodes.Status403Forbidden);
    }

    [Fact]
    public async Task Un_fichero_vacio_o_rechazado_por_el_lector_responde_400_sin_enviar_el_comando()
    {
        var mediador = new MediadorFalso(_ => throw new InvalidOperationException("no se debe enviar"));
        using var vacio = new MemoryStream();
        using var sinCabecera = Libro(hoja => hoja.Cell(1, 1).Value = "CIF");

        (await ImportarAsync(Fichero(vacio), mediador)).Should().BeOfType<ProblemHttpResult>()
            .Which.StatusCode.Should().Be(StatusCodes.Status400BadRequest);
        var rechazo = (await ImportarAsync(Fichero(sinCabecera), mediador)).Should().BeOfType<ProblemHttpResult>().Subject;
        rechazo.StatusCode.Should().Be(StatusCodes.Status400BadRequest);
        rechazo.ProblemDetails.Detail.Should().Contain("Razón social");
    }

    [Fact]
    public async Task Con_otro_analisis_del_Tenant_en_curso_responde_429_sin_leer_el_fichero()
    {
        var mediador = new MediadorFalso(_ => throw new InvalidOperationException("no se debe enviar"));
        using var limitador = Limitador();
        var tenant = Guid.NewGuid();
        using var ocupado = await limitador.IntentarEntrarAsync(tenant);
        using var archivo = LibroValido();

        var respuesta = await ImportacionEmpresasContratistasEndpoints.ImportarAsync(
            Fichero(archivo), new ClosedXmlLectorEmpresasContratistas(), mediador, new TenantFijo(tenant), limitador, new TextosQueDevuelvenLaClave(),
            CancellationToken.None);

        respuesta.Should().BeOfType<ProblemHttpResult>().Which.StatusCode.Should().Be(StatusCodes.Status429TooManyRequests);
    }

    private sealed class TextosQueDevuelvenLaClave : IStringLocalizer<TextosImportacionEmpresasContratistas>
    {
        public LocalizedString this[string name] => new(name, name);
        public LocalizedString this[string name, params object[] arguments] => new(name, name);
        public IEnumerable<LocalizedString> GetAllStrings(bool includeParentCultures) => [];
    }

    private sealed class TenantFijo(Guid tenantId) : ITenantActual
    {
        public Guid? TenantId => tenantId;
    }

    private sealed class MediadorFalso(Func<object, object> responder) : IMediator
    {
        public Task<TResponse> Send<TResponse>(IRequest<TResponse> request, CancellationToken cancellationToken = default) =>
            Task.FromResult((TResponse)responder(request));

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
