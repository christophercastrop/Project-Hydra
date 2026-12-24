// Arnés desechable: la pantalla, el servicio, el endpoint y las cabeceras reales con datos ficticios y sin base de datos.
using System.Collections.Concurrent;
using System.Security.Claims;
using System.Text.Encodings.Web;
using CaeManager.Application.Common;
using CaeManager.Application.Inbound.ContratosAcceso.Queries.ObtenerColaValidacionInbound;
using CaeManager.Application.Inbound.ContratosAcceso.Queries.ObtenerLecturaInbound;
using CaeManager.Application.Centros.Queries.ObtenerCentrosParaSelector;
using CaeManager.Application.Inbound.CatalogoBase.Queries;
using CaeManager.Application.Inbound.InformacionCentro;
using CaeManager.Application.Inbound.Requisitos.Queries;
using CaeManager.Application.TiposDocumento.Queries.ObtenerTiposDocumento;
using CaeManager.Domain.Common;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Inbound.Requisitos;
using CaeManager.Domain.Trabajadores;
using CaeManager.Web.Features.Inbound.Plantillas.Servicios;
using CaeManager.Web.Components.DesignSystem;
using CaeManager.Web.Components.Workspace;
using CaeManager.Web.Features.Inbound.Validacion;
using CaeManager.Web.Services;
using MediatR;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.Options;

namespace CaeManager.Web;

public static class ArnesVisor
{
    internal static readonly Guid Usuario = Guid.Parse("00000000-0000-0000-0000-0000000000a1");
    internal static readonly ConcurrentQueue<string> Peticiones = new();

    public static async Task CorrerAsync(string[] args)
    {
        if (args.Length > 4) System.Globalization.CultureInfo.DefaultThreadCurrentUICulture = System.Globalization.CultureInfo.DefaultThreadCurrentCulture = System.Globalization.CultureInfo.GetCultureInfo(args[4]);
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { ContentRootPath = args[1], ApplicationName = "CaeManager.Web" });
        builder.Configuration["Inbound:Validacion:Habilitado"] = "true";
        builder.WebHost.UseUrls(args[2]).UseStaticWebAssets();
        builder.Services.AddRazorComponents().AddInteractiveServerComponents(o => o.DetailedErrors = true);
        builder.Services.AddLocalization();
        builder.Services.AddSingleton(TimeProvider.System);
        builder.Services.AddScoped<ToastService>();
        var mediador = new MediadorArnes(args[3]);
        builder.Services.AddSingleton<IMediator>(mediador).AddSingleton<ISender>(mediador);
        builder.Services.AddValidacionInbound(builder.Configuration);
        builder.Services.AddSingleton<ICurrentUserService, UsuarioArnes>();
        builder.Services.AddSingleton<ITenantActual, TenantArnes>();
        builder.Services.AddScoped<ContextWorkspaceService>();
        builder.Services.AddSingleton<IPersonaEnCentroPorValidar>(new PersonaArnes(mediador));
        builder.Services.AddScoped<ResolutorPlantillasRequisitos>().AddScoped<IUsoDePlantillasRequisitos, UsoDePlantillasRequisitosNoDisponible>();
        builder.Services.AddAuthentication("Identity.Application").AddScheme<AuthenticationSchemeOptions, SesionArnes>("Identity.Application", null);
        builder.Services.AddAuthorization();
        builder.Services.AddCascadingAuthenticationState();
        var app = builder.Build();
        app.UseCabecerasSeguridad();
        app.UseStatusCodePagesWithReExecute("/arnes-no-encontrado");
        app.UseAuthentication();
        app.UseAuthorization();
        app.UseAntiforgery();
        app.Use(async (contexto, siguiente) =>
        {
            await siguiente();
            if (contexto.Request.Path.StartsWithSegments("/inbound/validacion/contratos"))
                Peticiones.Enqueue($"{contexto.Request.Path.Value![^45..^8]} rango={contexto.Request.Headers.Range} visor={contexto.Request.Query.ContainsKey("visor")} estado={contexto.Response.StatusCode} xfo={contexto.Response.Headers["X-Frame-Options"]}");
        });
        app.MapStaticAssets();
        app.MapGet("/arnes-no-encontrado", () => Results.Content("<h1>No encontrado</h1>", "text/html"));
        app.MapGet("/arnes/peticiones", () => Peticiones.ToArray());
        app.MapGet("/arnes/documentos", () => mediador.Cola.Select(d => $"/inbound/validacion/{ServicioValidacionInboundConBackend.IdDeFila(d.ContratoAccesoId, d.DocumentoOrigenId)} {d.Titular}").ToArray());
        app.MapArchivoValidacionInboundEndpoints();
        app.MapRazorComponents<ArnesApp>().AddInteractiveServerRenderMode();
        await app.RunAsync();
    }

    private sealed class UsuarioArnes : ICurrentUserService
    {
        public Task<Guid?> ObtenerUsuarioActualIdAsync() => Task.FromResult<Guid?>(Usuario);
        public Task<string?> ObtenerRolEfectivoAsync() => Task.FromResult<string?>("GestorCae");
        public Task<string?> ObtenerRolOrigenAsync() => Task.FromResult<string?>("GestorCae");
        public Task<Guid?> ObtenerTenantOrigenIdAsync() => Task.FromResult<Guid?>(Guid.Empty);
        public Task<bool> TieneDobleFactorActivoAsync() => Task.FromResult(true);
    }

    private sealed class PersonaArnes(MediadorArnes mediador) : IPersonaEnCentroPorValidar
    {
        public Task<PersonaEnCentro?> ResolverAsync(string? centro, string? trabajador, CancellationToken cancellationToken = default) =>
            Task.FromResult<PersonaEnCentro?>(new PersonaEnCentro(new FiltroPersonaEnCentro(mediador.Cola[0].TrabajadorId!.Value, new HashSet<Guid> { mediador.Cola[0].ContratoAccesoId }, new HashSet<Guid>()), "Lucía Ferrer Aznar", "Planta Zaragoza Norte"));
    }

    private sealed class TenantArnes : ITenantActual
    {
        public Guid? TenantId => Guid.Parse("00000000-0000-0000-0000-0000000000f1");
    }

    private sealed class SesionArnes(IOptionsMonitor<AuthenticationSchemeOptions> o, ILoggerFactory l, UrlEncoder u) : AuthenticationHandler<AuthenticationSchemeOptions>(o, l, u)
    {
        protected override Task<AuthenticateResult> HandleAuthenticateAsync() =>
            Task.FromResult(AuthenticateResult.Success(new(new ClaimsPrincipal(new ClaimsIdentity(
                [new(ClaimTypes.Name, "gestora"), new(ClaimTypes.Role, "GestorCae"), new(ClaimTypes.NameIdentifier, Usuario.ToString())], Scheme.Name)), Scheme.Name)));
    }

    private sealed class MediadorArnes(string carpeta) : IMediator
    {
        private static readonly Guid Contrato = Guid.Parse("00000000-0000-0000-0000-0000000000c1");
        private readonly HashSet<Guid> _resueltos = [];

        public List<DocumentoPendienteInboundDto> Cola { get; } =
        [
            Doc(1, "Formación PRL", "Lucía Ferrer Aznar (PDF)"),
            Doc(2, "Certificado de aptitud", "Marcos Vidal Soto (certificado)", certificado: true),
            Doc(3, "Entrega de EPI", "Nuria Campos Rey (PNG)"),
            Doc(4, "Autorización de maquinaria", "Tomás Gil Prado (HTML)"),
            Doc(5, "Recibo de cotización", "Elena Sanz Mora (sin acceso)"),
            Doc(6, "Plan de prevención", "Iván Rubio Lara (PDF largo)"),
        ];

        private static DocumentoPendienteInboundDto Doc(int n, string tipo, string titular, bool certificado = false) =>
            new(Contrato, Guid.Parse($"00000000-0000-0000-0000-0000000000d{n}"), tipo, Guid.NewGuid(), Guid.NewGuid(), titular, "12345678Z",
                "Montajes Moncayo S.L.", "B12345674", "Planta Zaragoza Norte", new DateOnly(2026, 3, 1), new DateOnly(2027, 3, 1),
                CaeManager.Domain.Documentos.EstadoVigenciaDocumento.VenceEnFecha, SoloConclusionAptitud: certificado, SubidoPorQuienValida: false,
                SubidoUtc: new DateTime(2026, 3, n, 9, 30, 0, DateTimeKind.Utc));

        public async Task<TResponse> Send<TResponse>(IRequest<TResponse> request, CancellationToken cancellationToken = default)
        {
            object? respuesta = request switch
            {
                ObtenerArchivoParaValidarInboundQuery archivo => Archivo(archivo.DocumentoId),
                ObtenerCriterioAceptacionInboundQuery => null,
                ObtenerCatalogoBaseQuery => new CatalogoBaseDto([], []),
                ObtenerCentrosParaGestionInboundQuery => new List<CentroSelectorDto> { new(Contrato, "Planta Zaragoza Norte", "Cliente ficticio S.A.", "Montajes Moncayo S.L.", Usuario) },
                ObtenerTiposDocumentoQuery => Tipos,
                ObtenerEquivalenciasDocumentalesQuery => new EquivalenciasDocumentalesDto([], true, true),
                ObtenerPlantillaRequisitosPorIdQuery => new PlantillaRequisitosDto(Contrato, TipoPlantillaRequisitos.DeCentro, Contrato, true, Usuario,
                [
                    Req(0, OrigenRequisito.PropioTenant, EntidadRequisito.Trabajador, 12, 1), Req(1, OrigenRequisito.PropioTenant, EntidadRequisito.Trabajador, 24, 15),
                    Req(2, OrigenRequisito.PropioTenant, EntidadRequisito.Empresa, 12, null), Req(3, OrigenRequisito.LegalN1, EntidadRequisito.Trabajador, 12, null),
                    Req(4, OrigenRequisito.ExigenciaN3, EntidadRequisito.VehiculoOMaquina, 1, null),
                ], PuedeEditar: true),
                ObtenerColaValidacionInboundQuery => Cola.Where(d => !_resueltos.Contains(d.DocumentoOrigenId)).ToList(),
                _ => typeof(TResponse) == typeof(Result<int>) ? Result.Exito(0)
                    : typeof(TResponse) == typeof(Result<Guid>) ? Result.Exito(Guid.NewGuid())
                    : typeof(TResponse) == typeof(Result) ? Result.Exito() : null,
            };
            await Task.Delay(150, cancellationToken); return (TResponse)respuesta!;
        }

        private static readonly List<TipoDocumentoListaDto> Tipos = [.. new[] { "Certificado de aptitud médica", "Formación PRL del puesto", "Seguro de responsabilidad civil", "Entrega de EPI", "Inspección técnica del vehículo" }
            .Select((nombre, i) => new TipoDocumentoListaDto(Guid.Parse($"00000000-0000-0000-0000-0000000000e{i}"), nombre, null, false, 0, AmbitoAplicacion.Trabajador, RequisitoDocumental.No, NaturalezaJuridica.RequisitoCliente, null, null, null, null, false, false, false, default, []))];

        private static RequisitoPlantillaDto Req(int n, OrigenRequisito origen, EntidadRequisito entidad, int meses, int? tolerancia) =>
            new(Guid.Parse($"00000000-0000-0000-0000-0000000000b{n}"), Tipos[n].Id, null, entidad, origen, ModoVigenciaRequisito.Fija, meses, tolerancia, true,
                n == 0 ? "Apto para trabajos en altura." : null, DestinatarioRequisito.Todos, TiposContratacion.Todos, [], AmbitoDocumentoRequisito.GeneralTec, true);

        private ContenidoArchivoInboundDto? Archivo(Guid id) => id.ToString()[^1] switch
        {
            '1' or '2' => new(File.ReadAllBytes(Path.Combine(carpeta, "uno.pdf")), "application/pdf"),
            '6' => new(File.ReadAllBytes(Path.Combine(carpeta, "largo.pdf")), "application/pdf"),
            '3' => new(File.ReadAllBytes(Path.Combine(carpeta, "imagen.png")), "image/png"),
            '4' => new("<script>parent.document.title='ejecutado'</script>"u8.ToArray(), "text/html"),
            _ => null,
        };

        public Task Send<TRequest>(TRequest request, CancellationToken cancellationToken = default) where TRequest : IRequest => throw new NotSupportedException();
        public Task<object?> Send(object request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public IAsyncEnumerable<TResponse> CreateStream<TResponse>(IStreamRequest<TResponse> request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public IAsyncEnumerable<object?> CreateStream(object request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task Publish(object notification, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task Publish<TNotification>(TNotification notification, CancellationToken cancellationToken = default) where TNotification : INotification => Task.CompletedTask;
    }
}