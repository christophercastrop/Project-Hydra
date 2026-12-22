using AngleSharp.Dom;
using Bunit;
using CaeManager.Application.Centros.Commands.EditarCanalGestion;
using CaeManager.Application.Centros.Queries.ObtenerCanalesGestionDeCentro;
using CaeManager.Application.Centros.Queries.ObtenerCentroPorId;
using CaeManager.Application.Centros.Queries.ObtenerEstadoCentro;
using CaeManager.Application.Common;
using CaeManager.Application.Integraciones;
using CaeManager.Application.Integraciones.Queries.ObtenerProveedoresPlataformaCae;
using CaeManager.Application.Reclamaciones.Queries.ObtenerLoteReclamacion;
using CaeManager.Application.Reclamaciones.Queries.ObtenerUltimaReclamacionCliente;
using CaeManager.Domain.Centros;
using CaeManager.Domain.Common;
using CaeManager.Web.Components.DesignSystem;
using CaeManager.Web.Components.Workspace;
using CaeManager.Web.Features.Centros.Components;
using FluentAssertions;
using MediatR;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace CaeManager.Web.Tests;

/// <summary>
/// La lectura no devuelve una dirección que pueda llevar credenciales. Editar ese acceso no puede borrarla: el formulario lo
/// dice y solo la cambia si se escribe otra.
/// </summary>
public class CentroWorkspacePanelCanalDireccionOcultaTests : BunitContext
{
    private const string Guardada = "https://portal.example.test/centro";
    private const string Otra = "https://otro.example.test/centro";
    private const string Aviso = "Se conserva si no escribes otra";

    private sealed class MediatorFalso(CentroDetalleDto detalle, CanalGestionResumenDto canal) : IMediator
    {
        public ListaSegura<object> Enviadas { get; } = [];

        public Task<TResponse> Send<TResponse>(IRequest<TResponse> request, CancellationToken cancellationToken = default)
        {
            Enviadas.Add(request);
            object? valor = request switch
            {
                ObtenerCentroPorIdQuery => detalle,
                ObtenerUltimaReclamacionClienteQuery => null,
                ObtenerLoteReclamacionQuery => Array.Empty<LoteReclamacionClienteDto>(),
                ObtenerEstadoCentroQuery => null,
                ObtenerCanalesGestionDeCentroQuery => (IReadOnlyList<CanalGestionResumenDto>)[canal],
                ObtenerProveedoresPlataformaCaeQuery => (IReadOnlyList<ProveedorPlataformaCaeListaDto>)[],
                EditarCanalGestionCommand => Result.Exito(),
                _ => throw new NotSupportedException($"Consulta no prevista en este test: {request.GetType().Name}.")
            };
            return Task.FromResult((TResponse)valor!);
        }

        public Task Send<TRequest>(TRequest request, CancellationToken cancellationToken = default) where TRequest : IRequest =>
            Task.CompletedTask;

        public Task<object?> Send(object request, CancellationToken cancellationToken = default) =>
            Task.FromResult<object?>(null);

        public IAsyncEnumerable<TResponse> CreateStream<TResponse>(IStreamRequest<TResponse> request, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public IAsyncEnumerable<object?> CreateStream(object request, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task Publish(object notification, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task Publish<TNotification>(TNotification notification, CancellationToken cancellationToken = default)
            where TNotification : INotification => Task.CompletedTask;
    }

    private sealed class UsuarioActualFalso : ICurrentUserService
    {
        public Task<Guid?> ObtenerUsuarioActualIdAsync() => Task.FromResult<Guid?>(Guid.NewGuid());
        public Task<string?> ObtenerRolOrigenAsync() => ObtenerRolEfectivoAsync();
        public Task<string?> ObtenerRolEfectivoAsync() => Task.FromResult<string?>("GestorCae");
        public Task<Guid?> ObtenerTenantOrigenIdAsync() => Task.FromResult<Guid?>(Guid.NewGuid());
        public Task<bool> TieneDobleFactorActivoAsync() => Task.FromResult(true);
    }

    private sealed class SinCandidatos : IResolucionProveedorPlataformaCaeService
    {
        public Task<IReadOnlyList<ProveedorPlataformaCaeCandidatoDto>> ResolverPorUrlAsync(string url, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<ProveedorPlataformaCaeCandidatoDto>>([]);
        public Task<IReadOnlyList<ProveedorPlataformaCaeCandidatoDto>> ResolverPorDominioCorreoAsync(string email, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<ProveedorPlataformaCaeCandidatoDto>>([]);
    }

    private sealed class AlmacenArchivosQueNadieDebeTocar : IFileStorageService
    {
        private static Exception NoDeberia() => new NotSupportedException("Este test no sube archivos.");
        public Task<string> GuardarAsync(Stream contenido, string nombreArchivoOriginal, CancellationToken cancellationToken = default) => throw NoDeberia();
        public Task<Stream> AbrirAsync(string identificador, CancellationToken cancellationToken = default) => throw NoDeberia();
        public Task EliminarAsync(string identificador, CancellationToken cancellationToken = default) => throw NoDeberia();
    }

    private async Task<(IRenderedComponent<CentroWorkspacePanel> Cut, MediatorFalso Mediador)> AbrirEdicionAsync(string? url, bool oculta)
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        this.ConRolDeEscritura();
        var centroId = Guid.NewGuid();
        var mediador = new MediatorFalso(
            new CentroDetalleDto(centroId, Guid.NewGuid(), "Refrielectric S.A.", Guid.NewGuid(), "Montajes Ebro S.L.",
                "Centro Logístico Norte", "C-001", null, null, null, Guid.NewGuid()),
            new CanalGestionResumenDto(Guid.NewGuid(), TipoCanalGestion.Plataforma, "Acceso principal", true, Guid.NewGuid(), "Portal",
                url, null, null, null, false, Guid.NewGuid(), oculta));
        Services.AddScoped<IMediator>(_ => mediador);
        Services.AddScoped<ToastService>();
        Services.AddScoped<ContextWorkspaceService>();
        Services.AddScoped<ICurrentUserService, UsuarioActualFalso>();
        Services.AddScoped<IFileStorageService, AlmacenArchivosQueNadieDebeTocar>();
        Services.AddScoped<IResolucionProveedorPlataformaCaeService, SinCandidatos>();
        Services.AddSingleton(typeof(ILogger<>), typeof(NullLogger<>));
        Services.AddLocalization();

        var cut = Render<CentroWorkspacePanel>(p => p
            .Add(c => c.EntidadId, centroId)
            .Add(c => c.PestanaActiva, "plataforma"));
        cut.WaitForAssertion(() => cut.Markup.Should().Contain("Acceso principal"));
        if (oculta)
            cut.Markup.Should().Contain("Guardada, pero no se muestra", "la ficha no puede parecer sin dirección");
        await Boton(cut, "Editar").ClickAsync(new MouseEventArgs());
        await Control(cut, "Para qué sirve este acceso").InputAsync(new ChangeEventArgs { Value = "Otro nombre" });
        return (cut, mediador);
    }

    private static IElement Control(IRenderedComponent<CentroWorkspacePanel> cut, string etiqueta) =>
        cut.Find("#" + cut.FindAll("label").Single(l => l.TextContent.Trim() == etiqueta).GetAttribute("for"));

    private static IElement Boton(IRenderedComponent<CentroWorkspacePanel> cut, string texto) =>
        cut.FindAll("button").Single(b => b.TextContent.Trim() == texto);

    [Theory]
    // Oculta: sin escribir nada se conserva; solo se cambia si se escribe otra.
    [InlineData(null, true, null, false, null)]
    [InlineData(null, true, Otra, true, Otra)]
    // A la vista: sin tocarla se conserva, y vaciar el campo la vacía.
    [InlineData(Guardada, false, null, false, Guardada)]
    [InlineData(Guardada, false, Otra, true, Otra)]
    [InlineData(Guardada, false, "", true, null)]
    public async Task Guardar_solo_cambia_la_direccion_si_se_escribe_otra_o_se_vacia_la_que_se_ve(
        string? devuelta, bool oculta, string? escrita, bool cambia, string? enviada)
    {
        var (cut, mediador) = await AbrirEdicionAsync(devuelta, oculta);

        if (oculta)
            cut.Markup.Should().Contain(Aviso);
        else
            cut.Markup.Should().NotContain(Aviso);
        if (escrita is not null)
            await Control(cut, "URL de acceso").InputAsync(new ChangeEventArgs { Value = escrita });
        await Boton(cut, "Guardar").ClickAsync(new MouseEventArgs());

        var comando = mediador.Enviadas.OfType<EditarCanalGestionCommand>().Should().ContainSingle().Subject;
        comando.EtiquetaProposito.Should().Be("Otro nombre", "barrera: se guardó la edición");
        comando.CambiarUrlAcceso.Should().Be(cambia);
        comando.UrlAcceso.Should().Be(enviada);
    }
}
