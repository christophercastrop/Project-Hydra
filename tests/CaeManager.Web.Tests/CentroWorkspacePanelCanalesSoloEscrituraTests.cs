using AngleSharp.Dom;
using Bunit;
using CaeManager.Application.Centros.Commands.MarcarCanalGestionPrincipal;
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
using CaeManager.Infrastructure.Identity;
using CaeManager.Web.Components.DesignSystem;
using CaeManager.Web.Components.Workspace;
using CaeManager.Web.Features.Centros.Components;
using FluentAssertions;
using MediatR;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace CaeManager.Web.Tests;

/// <summary>
/// Pestaña «Plataforma» del panel del Centro: las acciones de cada acceso de gestión
/// documental (Editar, Marcar principal, Eliminar) acaban en ICommand que el servidor
/// deniega al rol Consulta, así que solo se ofrecen con escritura. Defecto de presentación,
/// no de autorización: el servidor ya rechazaba. Lo que el panel enseña hoy por rol en esta
/// pestaña: lectura (accesos y sus campos) para todos; «Añadir acceso» y las tres acciones
/// por acceso solo con escritura.
/// </summary>
public class CentroWorkspacePanelCanalesSoloEscrituraTests : BunitContext
{
    private sealed class MediatorFalso(CentroDetalleDto detalle) : IMediator
    {
        public int MarcadosPrincipal { get; private set; }
        public int LecturasDeAccesos { get; private set; }

        public TaskCompletionSource<Result> MarcarEnVuelo { get; } = new();

        public Task<TResponse> Send<TResponse>(IRequest<TResponse> request, CancellationToken cancellationToken = default)
        {
            if (request is MarcarCanalGestionPrincipalCommand)
            {
                MarcadosPrincipal++;
                return (Task<TResponse>)(object)MarcarEnVuelo.Task;
            }

            if (request is ObtenerCanalesGestionDeCentroQuery)
                LecturasDeAccesos++;

            object? valor = request switch
            {
                ObtenerCentroPorIdQuery => detalle,
                ObtenerUltimaReclamacionClienteQuery => null,
                ObtenerLoteReclamacionQuery => Array.Empty<LoteReclamacionClienteDto>(),
                ObtenerEstadoCentroQuery => null,
                ObtenerCanalesGestionDeCentroQuery => (IReadOnlyList<CanalGestionResumenDto>)
                [
                    new(Guid.NewGuid(), TipoCanalGestion.Plataforma, "Acceso principal", true, null, null,
                        "https://portal.example.test", null, null, null, false, Guid.NewGuid()),
                    new(Guid.NewGuid(), TipoCanalGestion.Plataforma, "Acceso secundario", false, null, null,
                        "https://otro.example.test", null, null, null, false, Guid.NewGuid()),
                ],
                ObtenerProveedoresPlataformaCaeQuery => (IReadOnlyList<ProveedorPlataformaCaeListaDto>)[],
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

    private sealed class UsuarioActualFalso(string rol) : ICurrentUserService
    {
        public Task<Guid?> ObtenerUsuarioActualIdAsync() => Task.FromResult<Guid?>(Guid.NewGuid());
        public Task<string?> ObtenerRolOrigenAsync() => ObtenerRolEfectivoAsync();
        public Task<string?> ObtenerRolEfectivoAsync() => Task.FromResult<string?>(rol);
        public Task<Guid?> ObtenerTenantOrigenIdAsync() => Task.FromResult<Guid?>(Guid.NewGuid());
        public Task<bool> TieneDobleFactorActivoAsync() => Task.FromResult(true);
    }

    private sealed class ResolucionProveedorQueNadieDebeTocar : IResolucionProveedorPlataformaCaeService
    {
        private static Exception NoDeberia() => new NotSupportedException("Este test no resuelve proveedores.");
        public Task<IReadOnlyList<ProveedorPlataformaCaeCandidatoDto>> ResolverPorUrlAsync(string url, CancellationToken cancellationToken = default) => throw NoDeberia();
        public Task<IReadOnlyList<ProveedorPlataformaCaeCandidatoDto>> ResolverPorDominioCorreoAsync(string email, CancellationToken cancellationToken = default) => throw NoDeberia();
    }

    private sealed class AlmacenArchivosQueNadieDebeTocar : IFileStorageService
    {
        private static Exception NoDeberia() => new NotSupportedException("Este test no sube archivos.");
        public Task<string> GuardarAsync(Stream contenido, string nombreArchivoOriginal, CancellationToken cancellationToken = default) => throw NoDeberia();
        public Task<Stream> AbrirAsync(string identificador, CancellationToken cancellationToken = default) => throw NoDeberia();
        public Task EliminarAsync(string identificador, CancellationToken cancellationToken = default) => throw NoDeberia();
    }

    private MediatorFalso _mediador = null!;

    private IRenderedComponent<CentroWorkspacePanel> AbrirPestanaPlataforma(string rol)
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        this.ConRolDeEscritura(rol);
        var centroId = Guid.NewGuid();
        var mediador = _mediador = new MediatorFalso(new CentroDetalleDto(
            centroId, Guid.NewGuid(), "Refrielectric S.A.", Guid.NewGuid(), "Montajes Ebro S.L.",
            "Centro Logístico Norte", "C-001", null, null, null, Guid.NewGuid()));
        Services.AddScoped<IMediator>(_ => mediador);
        Services.AddScoped<ToastService>();
        Services.AddScoped<ContextWorkspaceService>();
        Services.AddScoped<ICurrentUserService>(_ => new UsuarioActualFalso(rol));
        Services.AddScoped<IFileStorageService, AlmacenArchivosQueNadieDebeTocar>();
        Services.AddScoped<IResolucionProveedorPlataformaCaeService, ResolucionProveedorQueNadieDebeTocar>();
        Services.AddSingleton(typeof(ILogger<>), typeof(NullLogger<>));
        Services.AddLocalization();

        var cut = Render<CentroWorkspacePanel>(p => p
            .Add(c => c.EntidadId, centroId)
            .Add(c => c.PestanaActiva, "plataforma"));
        cut.WaitForAssertion(() => cut.Markup.Should().Contain("Acceso secundario"));
        return cut;
    }

    private static IReadOnlyList<string> Botones(IRenderedComponent<CentroWorkspacePanel> cut) =>
        cut.FindAll("button").Select(b => b.TextContent.Trim()).ToList();

    [Fact]
    public void Consulta_ve_los_accesos_pero_no_Editar_Marcar_principal_ni_Eliminar()
    {
        var cut = AbrirPestanaPlataforma(Roles.Consulta);

        cut.Markup.Should().Contain("Acceso principal", "los accesos son lectura: se ven");
        Botones(cut).Should().NotContain(["Editar", "Marcar principal", "Eliminar", "Añadir acceso"]);
        cut.FindAll(".workspace-tarjeta-requisito-acciones").Should().BeEmpty();
    }

    [Fact]
    public void Un_rol_con_escritura_ve_Editar_Eliminar_y_Marcar_principal_solo_en_el_acceso_no_principal()
    {
        var cut = AbrirPestanaPlataforma(Roles.GestorCae);

        var botones = Botones(cut);
        botones.Count(b => b == "Editar").Should().Be(2);
        botones.Count(b => b == "Eliminar").Should().Be(2);
        botones.Count(b => b == "Marcar principal").Should().Be(1, "el principal ya lo es");
        botones.Should().Contain("Añadir acceso");
    }

    [Fact]
    public async Task Dos_clics_en_Marcar_principal_mandan_una_sola_orden()
    {
        var cut = AbrirPestanaPlataforma(Roles.GestorCae);
        IElement Marcar() => cut.FindAll("button").Single(b => b.TextContent.Contains("Marcar principal"));

        var primero = Marcar().ClickAsync(new MouseEventArgs());
        Marcar().HasAttribute("disabled").Should().BeTrue("la orden está en vuelo");
        var segundo = Marcar().ClickAsync(new MouseEventArgs());
        await cut.InvokeAsync(() => _mediador.MarcarEnVuelo.SetResult(Result.Exito()));
        await primero;
        await segundo;

        _mediador.MarcadosPrincipal.Should().Be(1);
        Marcar().HasAttribute("disabled").Should().BeFalse("al terminar se puede volver a usar");
    }

    [Fact]
    public async Task Si_no_se_sabe_si_se_guardo_el_acceso_principal_se_avisa_y_se_vuelve_a_leer()
    {
        var cut = AbrirPestanaPlataforma(Roles.GestorCae);
        var lecturas = _mediador.LecturasDeAccesos;

        var clic = cut.FindAll("button").Single(b => b.TextContent.Contains("Marcar principal")).ClickAsync(new MouseEventArgs());
        await cut.InvokeAsync(() => _mediador.MarcarEnVuelo.SetException(
            new ConfirmacionDeComandoInciertaException(new TimeoutException())));
        await clic;

        Services.GetRequiredService<ToastService>().Mensajes.Should().ContainSingle().Which.Tono.Should().Be(TonoToast.Advertencia);
        _mediador.LecturasDeAccesos.Should().Be(lecturas + 1);
    }
}
