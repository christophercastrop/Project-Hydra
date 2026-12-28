using Bunit;
using CaeManager.Application.Integraciones.Commands.CambiarActivoProveedorPlataforma;
using CaeManager.Application.Integraciones.Queries.ObtenerProveedoresPlataformaCae;
using CaeManager.Domain.Common;
using CaeManager.Web.Features.Integraciones.Pages;
using FluentAssertions;
using MediatR;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace CaeManager.Web.Tests;

/// <summary>Conectores CAE: no poder leer el catálogo no es lo mismo que un catálogo vacío ni que lo leído antes.</summary>
public class ConectoresCaeTests : BunitContext
{
    private static readonly Guid ConectorId = Guid.Parse("c1c1c1c1-0000-0000-0000-000000000001");

    private sealed class MediadorConectores : IMediator
    {
        public List<ProveedorPlataformaCaeListaDto> Catalogo { get; } = [new(ConectorId, "plataforma-uno", "Plataforma Uno", null, true, [])];
        public bool FallaElCatalogo { get; set; }
        public Error? RechazoDelCambio { get; set; }

        /// <summary>Retiene la respuesta de los cambios hasta que se complete.</summary>
        public TaskCompletionSource? CambioRetenido { get; set; }
        public List<Guid> Cambios { get; } = [];

        public async Task<TResponse> Send<TResponse>(IRequest<TResponse> request, CancellationToken cancellationToken = default)
        {
            if (request is CambiarActivoProveedorPlataformaCommand pedido)
            {
                Cambios.Add(pedido.ProveedorId);
                if (CambioRetenido is { } retenido) await retenido.Task;
            }
            object respuesta = request switch
            {
                ObtenerProveedoresPlataformaCaeQuery => FallaElCatalogo
                    ? throw new InvalidOperationException("catálogo caído")
                    : (IReadOnlyList<ProveedorPlataformaCaeListaDto>)Catalogo.ToList(),
                CambiarActivoProveedorPlataformaCommand c => Cambiar(c),
                _ => throw new NotSupportedException(request.GetType().Name),
            };
            return (TResponse)respuesta;
        }

        private Result Cambiar(CambiarActivoProveedorPlataformaCommand comando)
        {
            if (RechazoDelCambio is { } rechazo) return Result.Fallo(rechazo);
            Catalogo[0] = Catalogo[0] with { Activo = comando.Activo };
            return Result.Exito();
        }

        public Task Send<TRequest>(TRequest request, CancellationToken cancellationToken = default) where TRequest : IRequest => throw new NotSupportedException();
        public Task<object?> Send(object request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public IAsyncEnumerable<TResponse> CreateStream<TResponse>(IStreamRequest<TResponse> request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public IAsyncEnumerable<object?> CreateStream(object request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task Publish(object notification, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task Publish<TNotification>(TNotification notification, CancellationToken cancellationToken = default) where TNotification : INotification => Task.CompletedTask;
    }

    private IRenderedComponent<ConectoresCae> Renderizar(MediadorConectores mediador)
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        AddAuthorization().SetAuthorized("usuario");
        Services.AddLocalization();
        Services.AddScoped<IMediator>(_ => mediador);
        return Render<ConectoresCae>();
    }

    private static AngleSharp.Dom.IElement Boton(IRenderedComponent<ConectoresCae> cut, string texto) =>
        cut.FindAll("button").Single(b => b.TextContent.Trim() == texto);

    [Fact]
    public void Si_falla_la_lectura_se_avisa_sin_decir_que_el_catalogo_esta_vacio_y_se_puede_reintentar()
    {
        var mediador = new MediadorConectores { FallaElCatalogo = true };
        var cut = Renderizar(mediador);

        cut.Find("[data-testid=conectores-no-cargados]").GetAttribute("role").Should().Be("alert");
        cut.Markup.Should().Contain("No pudimos cargar los conectores").And.NotContain("Sin proveedores en el catálogo");

        mediador.FallaElCatalogo = false;
        cut.Find("[data-testid=reintentar-conectores]").Click();

        cut.FindAll("[data-testid=conectores-no-cargados]").Should().BeEmpty();
        cut.Find("tbody").TextContent.Should().Contain("Plataforma Uno");
    }

    [Fact]
    public void Si_el_cambio_se_guarda_y_la_relectura_falla_se_dice_y_no_se_enseña_el_estado_anterior()
    {
        var mediador = new MediadorConectores();
        var cut = Renderizar(mediador);
        mediador.FallaElCatalogo = true;

        Boton(cut, "Desactivar").Click();

        cut.FindAll("tbody").Should().BeEmpty("lo leído antes ya no es cierto");
        cut.Markup.Should().Contain("El cambio se ha guardado").And.NotContain("Sin proveedores en el catálogo");

        mediador.FallaElCatalogo = false;
        cut.Find("[data-testid=reintentar-conectores]").Click();
        Boton(cut, "Activar").Should().NotBeNull("se ve lo guardado");
    }

    [Fact]
    public async Task Con_un_cambio_en_curso_no_se_empieza_otro_y_si_la_relectura_falla_se_sigue_diciendo_que_se_guardo()
    {
        var mediador = new MediadorConectores { CambioRetenido = new(TaskCreationOptions.RunContinuationsAsynchronously) };
        mediador.Catalogo.Add(new(Guid.NewGuid(), "plataforma-dos", "Plataforma Dos", null, false, []));
        var cut = Renderizar(mediador);

        var primero = Boton(cut, "Desactivar").ClickAsync(new());
        Boton(cut, "Activar").HasAttribute("disabled").Should().BeTrue();
        // Un clic que ya venía de camino tampoco lo empieza.
        await cut.InvokeAsync(() => cut.FindComponents<CaeManager.Web.Components.DesignSystem.Boton>().Last().Instance.OnClick.InvokeAsync());
        mediador.FallaElCatalogo = true;
        mediador.CambioRetenido.SetResult();
        await primero;

        mediador.Cambios.Should().Equal(ConectorId);
        await cut.WaitForAssertionAsync(() => cut.Markup.Should().Contain("El cambio se ha guardado"));
    }

    [Fact]
    public void Un_cambio_rechazado_se_avisa_con_el_catalogo_a_la_vista()
    {
        var mediador = new MediadorConectores { RechazoDelCambio = Error.Crear("Prueba.Rechazo", "No se puede cambiar.") };
        var cut = Renderizar(mediador);

        Boton(cut, "Desactivar").Click();

        cut.Find(".aviso-error").TextContent.Should().Be("No se puede cambiar.");
        cut.Find("tbody").TextContent.Should().Contain("Plataforma Uno");
    }

    [Fact]
    public void Un_catalogo_vacio_de_verdad_lo_sigue_diciendo()
    {
        var mediador = new MediadorConectores();
        mediador.Catalogo.Clear();

        var cut = Renderizar(mediador);

        cut.Markup.Should().Contain("Sin proveedores en el catálogo");
        cut.FindAll("[data-testid=conectores-no-cargados]").Should().BeEmpty();
    }
}
