// Arnés desechable: la paleta y la ficha del Centro reales con datos ficticios y sin base de datos.
using System.Security.Claims;
using System.Text.Encodings.Web;
using CaeManager.Application.BusquedaGlobal.Queries.BuscarGlobal;
using CaeManager.Application.Common;
using CaeManager.Application.Inbound.ContratosAcceso.Queries;
using CaeManager.Application.Inbound.ContratosAcceso.Queries.CentrosInbound;
using CaeManager.Application.Inbound.ContratosAcceso.Queries.ObtenerContratosAcceso;
using CaeManager.Application.Inbound.ContratosAcceso.Queries.ObtenerDatosDeFilasContratoAcceso;
using CaeManager.Domain.Inbound.ContratosAcceso;
using CaeManager.Web.Components.DesignSystem;
using CaeManager.Web.Components.Layout;
using CaeManager.Web.Features.BusquedaGlobal;
using CaeManager.Web.Features.Inbound.CentroInbound;
using CaeManager.Web.Features.Inbound.ContratosAcceso.Servicios;
using CaeManager.Web.Features.Inbound.InformacionDelCentro;
using CaeManager.Web.Services;
using MediatR;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Options;

namespace CaeManager.Web;

public static class ArnesBuscador
{
    private static readonly Guid Norte = Guid.Parse("bbbbbbbb-1111-0000-0000-000000000001");
    private static readonly Guid Sur = Guid.Parse("bbbbbbbb-1111-0000-0000-000000000002");
    private static readonly Guid Pilar = Guid.Parse("aaaaaaaa-1111-0000-0000-000000000001");
    private static readonly Guid Marcos = Guid.Parse("aaaaaaaa-1111-0000-0000-000000000002");

    public static async Task CorrerAsync(string[] args)
    {
        if (args.Length > 3) System.Globalization.CultureInfo.DefaultThreadCurrentUICulture = System.Globalization.CultureInfo.DefaultThreadCurrentCulture = System.Globalization.CultureInfo.GetCultureInfo(args[3]);
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { ContentRootPath = args[1], ApplicationName = "CaeManager.Web" });
        builder.WebHost.UseUrls(args[2]).UseStaticWebAssets();
        builder.Services.AddRazorComponents().AddInteractiveServerComponents(o => o.DetailedErrors = true);
        builder.Services.AddLocalization();
        builder.Services.AddSingleton(TimeProvider.System);
        builder.Services.AddScoped<ToastService>().AddScoped<BusquedaGlobalService>().AddScoped<ResolutorContratosAcceso>();
        builder.Services.AddSingleton<IMediator, MediadorArnes>();
        builder.Services.AddSingleton<ITenantActual, TenantArnes>().AddSingleton<ILineaInboundVigente, LineaArnes>();
        builder.Services.AddSingleton<IBuscadorTrabajadoresConAcceso, BuscadorArnes>().AddSingleton<IAptosHoyDelCentro, AptosArnes>();
        builder.Services.AddSingleton<IInformacionDelCentro, InformacionArnes>();
        builder.Services.AddAuthentication("Identity.Application").AddScheme<AuthenticationSchemeOptions, SesionArnes>("Identity.Application", null);
        builder.Services.AddAuthorization();
        builder.Services.AddCascadingAuthenticationState();
        var app = builder.Build();
        app.UseCabecerasSeguridad();
        app.UseAuthentication();
        app.UseAuthorization();
        app.UseAntiforgery();
        app.MapStaticAssets();
        app.MapRazorComponents<ArnesApp>().AddInteractiveServerRenderMode();
        await app.RunAsync();
    }

    private sealed class TenantArnes : ITenantActual { public Guid? TenantId => Guid.Parse("00000000-0000-0000-0000-0000000000f1"); }

    private sealed class LineaArnes : ILineaInboundVigente
    {
        public Task<bool> EstaVigenteAsync(CancellationToken cancellationToken = default) => Task.FromResult(true);
    }

    private sealed class SesionArnes(IOptionsMonitor<AuthenticationSchemeOptions> o, ILoggerFactory l, UrlEncoder u) : AuthenticationHandler<AuthenticationSchemeOptions>(o, l, u)
    {
        protected override Task<AuthenticateResult> HandleAuthenticateAsync() =>
            Task.FromResult(AuthenticateResult.Success(new(new ClaimsPrincipal(new ClaimsIdentity(
                [new(ClaimTypes.Name, "gestora"), new(ClaimTypes.Role, "GestorCae"), new(ClaimTypes.NameIdentifier, "00000000-0000-0000-0000-0000000000a1")], Scheme.Name)), Scheme.Name)));
    }

    private sealed class BuscadorArnes : IBuscadorTrabajadoresConAcceso
    {
        public Task<TrabajadoresConAccesoEncontrados> BuscarAsync(string termino, CancellationToken cancellationToken) => termino.Trim().ToLowerInvariant() switch
        {
            "fallo" => throw new InvalidOperationException("fallo de prueba"),
            "sanjuán" => Task.FromResult(new TrabajadoresConAccesoEncontrados(
            [
                new(Marcos, Norte, "Marcos Sanjuán Vela", "Montajes Moncayo S.L.", "Planta Zaragoza Norte", "Apto para el acceso"),
                new(Pilar, Sur, "Pilar Sanjuán Aznar", "Montajes Moncayo S.L.", "Almacén Sur", "Vencido · en tolerancia"),
                new(Pilar, Norte, "Pilar Sanjuán Aznar", "Montajes Moncayo S.L.", "Planta Zaragoza Norte", "No apto para el acceso"),
                new(Guid.NewGuid(), Norte, "Víctor Hugo Sanjuán de la Fuente", "Instalaciones Eléctricas del Bajo Aragón S.L.U.", "Centro Logístico Intermodal Plaza, nave 14", "No apto para el acceso"),
            ], HayMas: true)),
            "12345678z" => Task.FromResult(new TrabajadoresConAccesoEncontrados([], false) { SoloPorNombre = true }),
            "garcía" => Task.FromResult(new TrabajadoresConAccesoEncontrados([], false) { Incompleta = true }),
            _ => Task.FromResult(TrabajadoresConAccesoEncontrados.Ninguno),
        };
    }

    private sealed class AptosArnes : IAptosHoyDelCentro
    {
        private static TrabajadorAptoHoy Fila(Guid id, string nombre, EstadoAptitudHoy estado, string? bloquea, string detalle, string empresa = "Montajes Moncayo S.L.") =>
            new(id, nombre, "***4512**", empresa, "Recurrente", estado, bloquea, detalle);

        public Task<IReadOnlyList<TrabajadorAptoHoy>?> ObtenerAsync(Guid centroId, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<TrabajadorAptoHoy>?>(
            [
                Fila(Guid.NewGuid(), "Andrés Lafuente Royo", EstadoAptitudHoy.NoApto, "Formación PRL del puesto", "Vencido el 30/10/26"),
                Fila(Guid.NewGuid(), "Beatriz Cólera Gil", EstadoAptitudHoy.EnTolerancia, "Entrega de EPI", "Tolerancia hasta el 31/12/26", "Limpiezas Ebro S.L."),
                Fila(Marcos, "Marcos Sanjuán Vela", EstadoAptitudHoy.Apto, null, "Siguiente vencimiento: 02/03/27"),
                Fila(Pilar, "Pilar Sanjuán Aznar", EstadoAptitudHoy.NoApto, "Certificado de aptitud", "Vencido el 18/12/26"),
                Fila(Guid.NewGuid(), "Teresa Muniesa Lou", EstadoAptitudHoy.Apto, null, "Siguiente vencimiento: 11/05/27", "Limpiezas Ebro S.L."),
            ]);
    }

    private sealed class InformacionArnes : IInformacionDelCentro
    {
        public Task<IReadOnlyList<DocumentoInformacionCentro>?> ListarAsync(Guid? centroId, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<DocumentoInformacionCentro>?>([]);
        public Task<CentrosParaPublicar?> CentrosAsync(CancellationToken cancellationToken = default) => Task.FromResult<CentrosParaPublicar?>(CentrosParaPublicar.SinPublicacion);
        public Task<ResultadoPublicacion> PublicarAsync(Guid centroId, string nombre, TipoInformacion tipo, ModalidadInformacion modalidad, ArchivoInformacion archivo, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<ResultadoPublicacion> PublicarVersionAsync(Guid documentoId, Guid token, ArchivoInformacion archivo, string cambio, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private sealed class MediadorArnes : IMediator
    {
        private static readonly Guid Contrato = Guid.Parse("00000000-0000-0000-0000-0000000000c1");
        private static readonly Guid Empresa = Guid.Parse("00000000-0000-0000-0000-0000000000e1");

        public Task<TResponse> Send<TResponse>(IRequest<TResponse> request, CancellationToken cancellationToken = default)
        {
            object? respuesta = request switch
            {
                BuscarGlobalQuery q => new ResultadoBusquedaGlobalDto([], q.Termino.Trim() == "fallo" ? [new ItemBusquedaDto(Norte, "Planta Zaragoza Norte", null, $"/centros/{Norte}")] : [], [], []),
                ObtenerCentroInboundPorIdQuery q => new CentroInboundDetalleDto(q.Id, q.Id == Norte ? "Planta Zaragoza Norte" : "Almacén Sur", "Polígono Malpica, calle E, 12 · 50016 Zaragoza", "Logística Delta Sur S.A."),
                ObtenerContratosAccesoQuery q => new List<ContratoAccesoDto>
                {
                    new(Contrato, Empresa, q.CentroId ?? Norte, Empresa, new DateOnly(2026, 1, 1), new DateOnly(2027, 12, 31), null, true, true, null, Guid.NewGuid(),
                        EstadoContratoAcceso.Activo, TipoContratoAcceso.Recurrente, PropiaActividadContrato.Si, 1, 10, null, null,
                        [new ParticipacionContratoAccesoDto(Guid.NewGuid(), Empresa, EstadoParticipacionContrato.Activa, new DateOnly(2026, 1, 1), null)]),
                },
                ObtenerDatosDeFilasContratoAccesoQuery q => q.ContratoIds.Select(id => new DatosFilaContratoAccesoDto(id, "Montajes Moncayo S.L.", "B12345674", "Planta Zaragoza Norte", "Logística Delta Sur S.A.")).ToList(),
                _ => typeof(TResponse).IsGenericType && typeof(TResponse).GetGenericArguments() is [var elemento] && typeof(TResponse).IsAssignableFrom(elemento.MakeArrayType())
                    ? Array.CreateInstance(elemento, 0) : null,
            };
            return respuesta is null && typeof(TResponse) != typeof(bool)
                ? Task.FromException<TResponse>(new NotSupportedException(request.GetType().Name)) : Task.FromResult(respuesta is null ? default! : (TResponse)respuesta);
        }

        public Task Send<TRequest>(TRequest request, CancellationToken cancellationToken = default) where TRequest : IRequest => Task.CompletedTask;
        public Task<object?> Send(object request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public IAsyncEnumerable<TResponse> CreateStream<TResponse>(IStreamRequest<TResponse> request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public IAsyncEnumerable<object?> CreateStream(object request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task Publish(object notification, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task Publish<TNotification>(TNotification notification, CancellationToken cancellationToken = default) where TNotification : INotification => Task.CompletedTask;
    }
}