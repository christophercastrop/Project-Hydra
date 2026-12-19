using Bunit;
using CaeManager.Application.Centros.Commands.AnadirAliasCentro;
using CaeManager.Application.Centros.Commands.QuitarAliasCentro;
using CaeManager.Application.Centros.Queries.ObtenerAliasDeCentro;
using CaeManager.Domain.Centros;
using CaeManager.Domain.Common;
using CaeManager.Infrastructure.Identity;
using CaeManager.Web.Features.Centros.Components;
using FluentAssertions;
using MediatR;
using Microsoft.Extensions.DependencyInjection;

namespace CaeManager.Web.Tests;

public class NombresAlternativosCentroTests : BunitContext
{
    private readonly MediadorFalso _mediador = new();

    public NombresAlternativosCentroTests()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        Services.AddLocalization();
        Services.AddSingleton<IMediator>(_mediador);
    }

    private static AliasDeCentroDto Alias(string texto, ClaseAliasCentro clase = ClaseAliasCentro.OtroNombre, params string[] tambienEn) =>
        new(Guid.NewGuid(), texto, clase, OrigenAliasCentro.Plataforma, "Ana Pérez", new DateTime(2026, 12, 1, 9, 0, 0, DateTimeKind.Utc), tambienEn);

    /// <summary>CampoTexto espera 300 ms tras teclear y el blur lo adelanta: hay que esperar a los dos (ver CampoTexto.ManejarBlurAsync).</summary>
    private static async Task EscribirAsync<T>(IRenderedComponent<T> cut, string texto) where T : Microsoft.AspNetCore.Components.IComponent
    {
        var escrito = cut.Find("input").InputAsync(new() { Value = texto });
        await cut.Find("input").BlurAsync(new());
        await escrito;
    }

    private void Entrar(string rol) => AddAuthorization().SetAuthorized("persona").SetRoles(rol);

    [Fact]
    public void Ensena_procedencia_autor_y_avisa_del_nombre_compartido()
    {
        Entrar(Roles.GestorCae);
        _mediador.Alias = [Alias("Río Claro", tambienEn: "Planta Sur"), Alias("Planta Norte II", ClaseAliasCentro.NoConfundir)];

        var cut = Render<NombresAlternativosCentro>(p => p.Add(x => x.CentroId, Guid.NewGuid()));

        cut.Markup.Should().Contain("Río Claro").And.Contain("Plataforma CAE · lo apuntó Ana Pérez el 01/12/2026")
            .And.Contain("También se llama así: Planta Sur").And.Contain("No confundir con Planta Norte II");
    }

    [Fact]
    public async Task Apuntar_y_quitar_mandan_su_orden_y_recargan()
    {
        Entrar(Roles.GestorCae);
        var alias = Alias("Río Claro");
        _mediador.Alias = [alias];
        var centroId = Guid.NewGuid();
        var cut = Render<NombresAlternativosCentro>(p => p.Add(x => x.CentroId, centroId));

        await EscribirAsync(cut, "Nave 3");
        await cut.FindAll("button").Single(b => b.TextContent.Trim() == "Apuntar nombre").ClickAsync(new());
        await cut.Find("button[aria-label='Quitar el nombre Río Claro']").ClickAsync(new());

        _mediador.Ordenes.Should().Equal(
            new AnadirAliasCentroCommand(centroId, "Nave 3", ClaseAliasCentro.OtroNombre, OrigenAliasCentro.Correo),
            new QuitarAliasCentroCommand(centroId, alias.Id));
        _mediador.Consultas.Should().Be(3);
    }

    [Fact]
    public void El_rol_Consulta_lee_pero_no_ve_acciones()
    {
        Entrar(Roles.Consulta);
        _mediador.Alias = [Alias("Río Claro")];

        var cut = Render<NombresAlternativosCentro>(p => p.Add(x => x.CentroId, Guid.NewGuid()));

        cut.Markup.Should().Contain("Río Claro");
        cut.FindAll("button, input, select").Should().BeEmpty();
    }

    [Fact]
    public void Si_falla_la_carga_no_dice_que_no_hay_nombres()
    {
        Entrar(Roles.GestorCae);
        _mediador.Falla = true;

        var cut = Render<NombresAlternativosCentro>(p => p.Add(x => x.CentroId, Guid.NewGuid()));

        cut.Markup.Should().Contain("No pudimos cargar los nombres").And.NotContain("Nadie ha apuntado");
    }

    [Fact]
    public async Task Al_elegir_el_Centro_de_un_correo_avisa_del_parecido_y_solo_guarda_con_el_boton()
    {
        Entrar(Roles.GestorCae);
        _mediador.Alias = [Alias("Planta Norte II", ClaseAliasCentro.NoConfundir)];
        var centroId = Guid.NewGuid();

        var cut = Render<RecordarNombreCentro>(p => p.Add(x => x.CentroId, centroId));

        cut.Markup.Should().Contain("No confundir con Planta Norte II");
        _mediador.Ordenes.Should().BeEmpty();

        await EscribirAsync(cut, "La nave");
        await cut.FindAll("button").Single(b => b.TextContent.Trim() == "Recordar nombre").ClickAsync(new());

        _mediador.Ordenes.Should().Equal(
            new AnadirAliasCentroCommand(centroId, "La nave", ClaseAliasCentro.OtroNombre, OrigenAliasCentro.Correo));
        cut.Markup.Should().Contain("Recordaremos «La nave»");
    }

    internal sealed class MediadorFalso : IMediator
    {
        public IReadOnlyList<AliasDeCentroDto> Alias { get; set; } = [];
        public bool Falla { get; set; }
        public int Consultas { get; private set; }
        public List<object> Ordenes { get; } = [];

        public Task<TResponse> Send<TResponse>(IRequest<TResponse> request, CancellationToken cancellationToken = default)
        {
            if (Falla) throw new InvalidOperationException("caída");
            if (request is ObtenerAliasDeCentroQuery)
            {
                Consultas++;
                return Task.FromResult((TResponse)Alias);
            }

            Ordenes.Add(request);
            return Task.FromResult((TResponse)(object)Result.Exito());
        }

        public Task Send<TRequest>(TRequest request, CancellationToken cancellationToken = default) where TRequest : IRequest => Task.CompletedTask;
        public Task<object?> Send(object request, CancellationToken cancellationToken = default) => Task.FromResult<object?>(null);
        public IAsyncEnumerable<TResponse> CreateStream<TResponse>(IStreamRequest<TResponse> request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public IAsyncEnumerable<object?> CreateStream(object request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task Publish(object notification, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task Publish<TNotification>(TNotification notification, CancellationToken cancellationToken = default) where TNotification : INotification => Task.CompletedTask;
    }
}
