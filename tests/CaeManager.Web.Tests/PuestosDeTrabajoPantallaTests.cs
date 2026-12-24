using Bunit;
using CaeManager.Application.Common;
using CaeManager.Application.Inbound.Puestos.Commands.CrearPuesto;
using CaeManager.Application.Inbound.Puestos.Commands.EditarPuesto;
using CaeManager.Application.Inbound.Puestos.Commands.HabilitarPuesto;
using CaeManager.Application.Inbound.Puestos.Queries;
using CaeManager.Domain.Common;
using CaeManager.Infrastructure.Identity;
using CaeManager.Web.Components.DesignSystem;
using CaeManager.Web.Components.Layout;
using CaeManager.Web.Features.Inbound.Configuracion.Puestos;
using FluentAssertions;
using MediatR;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;

namespace CaeManager.Web.Tests;

/// <summary>
/// Pantalla de puestos de trabajo de un Cliente empresarial: columnas, filtros, búsqueda, alta, edición y la casilla «Habilitado».
/// Los puestos y los documentos son de prueba: en runtime la pantalla solo enseña lo que devuelven las Queries.
/// </summary>
public class PuestosDeTrabajoPantallaTests : BunitContext
{
    private static readonly Guid ClienteId = Guid.Parse("aaaaaaaa-0000-0000-0000-000000000001");
    private static readonly Guid OtroClienteId = Guid.Parse("aaaaaaaa-0000-0000-0000-000000000002");
    private static readonly Guid PropioId = Guid.Parse("bbbbbbbb-0000-0000-0000-000000000001");
    private static readonly Guid ComunId = Guid.Parse("bbbbbbbb-0000-0000-0000-000000000002");
    private static readonly Guid TipoPedidoId = Guid.Parse("cccccccc-0000-0000-0000-000000000001");
    private static readonly Guid TipoLibreId = Guid.Parse("cccccccc-0000-0000-0000-000000000002");
    private static readonly Guid TipoArchivadoId = Guid.Parse("cccccccc-0000-0000-0000-000000000003");
    private static readonly Guid VersionPuesto = Guid.Parse("eeeeeeee-0000-0000-0000-000000000001");
    private static readonly Guid VersionHabilitacion = Guid.Parse("eeeeeeee-0000-0000-0000-000000000002");

    private static readonly PuestoDto Propio = new(PropioId, "Montaje", "7121", true,
        [new(TipoArchivadoId, "Curso retirado"), new(TipoPedidoId, "Formación")], true, VersionPuesto, VersionHabilitacion);
    private static readonly PuestoDto Comun = new(ComunId, "Vigilancia", null, false, [], false, null, null);

    private readonly MediadorDePrueba _mediador = new();

    public PuestosDeTrabajoPantallaTests()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        Services.AddLocalization();
        Services.AddScoped<IMediator>(_ => _mediador);
        Services.AddScoped<ToastService>();
    }

    private IRenderedComponent<PuestosDeTrabajo> Cargada(string rol = Roles.GestorCae)
    {
        this.ConRolDeEscritura(rol);
        var cut = Render<PuestosDeTrabajo>();
        cut.WaitForState(() => !cut.Markup.Contains("esqueleto-lista"), TimeSpan.FromSeconds(5));
        return cut;
    }

    private static AngleSharp.Dom.IElement Boton(IRenderedComponent<PuestosDeTrabajo> cut, string texto, string ambito = "") =>
        cut.FindAll($"{ambito} button".Trim()).First(b => b.TextContent.Trim() == texto);

    private static IEnumerable<string?> Filas(IRenderedComponent<PuestosDeTrabajo> cut) =>
        cut.FindAll("tr[data-puesto]").Select(f => f.GetAttribute("data-puesto"));

    [Fact]
    public void Ensena_los_puestos_con_sus_documentos_y_lo_habilitado_sin_columna_de_Trabajadores()
    {
        var cut = Cargada();

        cut.FindAll("thead th").Select(t => t.TextContent.Trim()).Should().Equal("Puesto", "Documentos que se piden", "Habilitado");
        var propio = cut.Find($"tr[data-puesto='{PropioId}']");
        propio.TextContent.Should().Contain("Montaje").And.Contain("CNO-11 7121").And.Contain("Curso retirado, Formación");
        propio.QuerySelector("input[type=checkbox]")!.HasAttribute("checked").Should().BeTrue();
        var comun = cut.Find($"tr[data-puesto='{ComunId}']");
        comun.QuerySelector("input[type=checkbox]")!.HasAttribute("checked").Should().BeFalse();
        comun.QuerySelectorAll("button").Should().BeEmpty("un puesto común no se edita");
        cut.FindAll("[data-pieza='catalogo-vacio']").Should().BeEmpty();
    }

    [Fact]
    public async Task Los_filtros_y_la_busqueda_acotan_la_lista()
    {
        var cut = Cargada();
        // Cada opción lleva su recuento: el total detrás de «Todos» y el de cada origen delante de su nombre.
        cut.FindAll(".franja-estado button").Select(b => b.TextContent.Trim())
            .Should().Equal("Todos2", "1De su actividad", "1Comunes");

        await cut.Find("[data-estado='comunes']").ClickAsync(new());
        Filas(cut).Should().Equal(ComunId.ToString());
        await cut.Find("[data-estado='comunes']").ClickAsync(new());
        Filas(cut).Should().HaveCount(2);

        cut.Markup.Should().Contain("Buscar por puesto, oficio u ocupación (CNO-11)");
        await cut.ElegirPorValorAsync("puestos-buscar", PropioId.ToString());
        Filas(cut).Should().Equal(PropioId.ToString());

        await cut.Find("[data-estado='comunes']").ClickAsync(new());
        cut.Markup.Should().Contain("Ningún puesto coincide con los filtros");
        await Boton(cut, "Quitar filtros").ClickAsync(new());
        Filas(cut).Should().HaveCount(2);
    }

    [Fact]
    public void Con_el_catalogo_comun_vacio_lo_dice_y_deja_crear()
    {
        _mediador.Puestos = [];

        var cut = Cargada();

        cut.Find("[data-pieza='catalogo-vacio']").TextContent.Should().Contain("Todavía no hay puestos comunes");
        cut.Markup.Should().Contain("Este Cliente todavía no tiene puestos");
        cut.FindAll("button").Where(b => b.TextContent.Trim() == "Crear puesto").Should().HaveCount(2, "en la cabecera y en el vacío");
    }

    [Fact]
    public void Sin_Clientes_a_cargo_o_si_falla_la_lectura_no_ofrece_crear()
    {
        _mediador.SinClientes = true;
        var cut = Cargada();
        cut.Markup.Should().Contain("No tienes ningún Cliente a tu cargo");
        cut.FindAll("button").Should().NotContain(b => b.TextContent.Trim() == "Crear puesto");

        _mediador.FallaLaLectura = true;
        var roto = Render<PuestosDeTrabajo>();
        roto.WaitForAssertion(() => roto.Markup.Should().Contain("No se han podido cargar los puestos"));
    }

    [Fact]
    public async Task Crear_valida_en_el_formulario_y_envia_los_datos_del_Cliente_elegido()
    {
        var cut = Cargada();
        await cut.ElegirPorValorAsync("puestos-cliente", OtroClienteId.ToString());
        cut.WaitForAssertion(() => _mediador.Enviadas.OfType<ObtenerPuestosQuery>().Last().ClienteEmpresarialId.Should().Be(OtroClienteId));
        cut.WaitForElement("tr[data-puesto]");

        await Boton(cut, "Crear puesto").ClickAsync(new());
        await Boton(cut, "Crear puesto", "[role=dialog]").ClickAsync(new());
        cut.Markup.Should().Contain("Escribe el nombre del puesto.");
        _mediador.Enviadas.OfType<CrearPuestoCommand>().Should().BeEmpty();

        await cut.FindAll("[role=dialog] input")[0].InputAsync(new ChangeEventArgs { Value = "Soldadura" });
        await cut.FindAll("[role=dialog] input")[1].InputAsync(new ChangeEventArgs { Value = "73" });
        await Boton(cut, "Crear puesto", "[role=dialog]").ClickAsync(new());
        cut.Markup.Should().Contain("El código de ocupación tiene cuatro cifras.");
        await cut.FindAll("[role=dialog] input")[1].InputAsync(new ChangeEventArgs { Value = "7312" });
        await cut.ElegirPorValorAsync("puesto-documentos", TipoLibreId.ToString());
        await Boton(cut, "Crear puesto", "[role=dialog]").ClickAsync(new());

        cut.WaitForAssertion(() => _mediador.Enviadas.OfType<CrearPuestoCommand>().Should().ContainSingle());
        var enviado = _mediador.Enviadas.OfType<CrearPuestoCommand>().Single();
        enviado.ClienteEmpresarialId.Should().Be(OtroClienteId);
        enviado.Datos.Nombre.Should().Be("Soldadura");
        enviado.Datos.CodigoCno.Should().Be("7312");
        enviado.Datos.TipoDocumentoIds.Should().Equal(TipoLibreId);
        cut.WaitForAssertion(() => cut.FindAll("[role=dialog]").Should().BeEmpty());
    }

    [Fact]
    public async Task Editar_sin_tocar_los_documentos_conserva_el_que_se_archivo()
    {
        var cut = Cargada();

        await cut.Find($"tr[data-puesto='{PropioId}'] button").ClickAsync(new());
        await cut.FindAll("[role=dialog] input")[0].InputAsync(new ChangeEventArgs { Value = "Montaje en altura" });
        await Boton(cut, "Guardar cambios", "[role=dialog]").ClickAsync(new());

        cut.WaitForAssertion(() => _mediador.Enviadas.OfType<EditarPuestoCommand>().Should().ContainSingle());
        var enviado = _mediador.Enviadas.OfType<EditarPuestoCommand>().Single();
        enviado.PuestoId.Should().Be(PropioId);
        enviado.Version.Should().Be(VersionPuesto);
        enviado.Datos.TipoDocumentoIds.Should().BeEquivalentTo([TipoArchivadoId, TipoPedidoId]);
    }

    [Fact]
    public async Task Un_rechazo_al_guardar_se_queda_en_el_formulario()
    {
        _mediador.Escritura = Result.Fallo(Error.Crear("Puestos.NombreDuplicado", "Este Cliente ya tiene un puesto con ese nombre."));
        var cut = Cargada();

        await cut.Find($"tr[data-puesto='{PropioId}'] button").ClickAsync(new());
        await cut.FindAll("[role=dialog] input")[0].InputAsync(new ChangeEventArgs { Value = "Vigilancia" });
        await Boton(cut, "Guardar cambios", "[role=dialog]").ClickAsync(new());

        cut.WaitForAssertion(() => cut.Find("[role=dialog]").TextContent.Should().Contain("Este Cliente ya tiene un puesto con ese nombre."));
    }

    [Fact]
    public async Task La_casilla_envia_la_version_leida_y_si_falla_vuelve_a_lo_guardado()
    {
        var cut = Cargada();
        await cut.Find($"tr[data-puesto='{PropioId}'] input").ChangeAsync(new ChangeEventArgs { Value = false });
        cut.WaitForAssertion(() => _mediador.Enviadas.OfType<HabilitarPuestoCommand>().Should()
            .Equal(new HabilitarPuestoCommand(ClienteId, PropioId, false, VersionHabilitacion)));

        _mediador.Escritura = Result.Fallo(ConcurrenciaOptimista.Conflicto("este puesto"));
        await cut.Find($"tr[data-puesto='{ComunId}'] input").ChangeAsync(new ChangeEventArgs { Value = true });
        cut.WaitForAssertion(() => _mediador.Enviadas.OfType<HabilitarPuestoCommand>().Last().Should()
            .Be(new HabilitarPuestoCommand(ClienteId, ComunId, true, null)));
        cut.WaitForAssertion(() => cut.Find($"tr[data-puesto='{ComunId}'] input").HasAttribute("checked").Should().BeFalse());
    }

    [Fact]
    public void Quien_no_puede_gestionar_ve_los_puestos_sin_cambiarlos()
    {
        _mediador.PuedeGestionar = false;

        var cut = Cargada();

        cut.FindAll("tr[data-puesto] input").Should().HaveCount(2).And.OnlyContain(i => i.HasAttribute("disabled"));
        cut.FindAll("tr[data-puesto] button").Should().BeEmpty();
        cut.FindAll("button").Should().NotContain(b => b.TextContent.Trim() == "Crear puesto");
    }

    private sealed class MediadorDePrueba : IMediator
    {
        public IReadOnlyList<PuestoDto> Puestos { get; set; } = [Propio, Comun];
        public bool PuedeGestionar { get; set; } = true;
        public bool SinClientes { get; set; }
        public bool FallaLaLectura { get; set; }
        public Result Escritura { get; set; } = Result.Exito();
        public ListaSegura<object> Enviadas { get; } = [];

        public async Task<TResponse> Send<TResponse>(IRequest<TResponse> request, CancellationToken cancellationToken = default)
        {
            await Task.Yield();
            Enviadas.Add(request);
            return (TResponse)(request switch
            {
                ObtenerPuestosQuery when FallaLaLectura => throw new InvalidOperationException("sin lectura"),
                ObtenerPuestosQuery when SinClientes => new PuestosDto([], null, [], PuedeGestionar, []),
                ObtenerPuestosQuery q => new PuestosDto(
                    [new(ClienteId, "Cliente Uno"), new(OtroClienteId, "Cliente Dos")], q.ClienteEmpresarialId ?? ClienteId, Puestos, PuedeGestionar,
                    [new(TipoPedidoId, "Formación"), new(TipoLibreId, "Aptitud")]),
                CrearPuestoCommand => (object)(Escritura.EsExitoso ? Result.Exito(Guid.NewGuid()) : Result.Fallo<Guid>(Escritura.Error)),
                EditarPuestoCommand or HabilitarPuestoCommand => Escritura,
                _ => throw new NotSupportedException($"Petición no prevista en este test: {request.GetType().Name}."),
            });
        }

        public Task Send<TRequest>(TRequest request, CancellationToken cancellationToken = default) where TRequest : IRequest =>
            Task.CompletedTask;

        public Task<object?> Send(object request, CancellationToken cancellationToken = default) => Task.FromResult<object?>(null);

        public IAsyncEnumerable<TResponse> CreateStream<TResponse>(IStreamRequest<TResponse> request, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public IAsyncEnumerable<object?> CreateStream(object request, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task Publish(object notification, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task Publish<TNotification>(TNotification notification, CancellationToken cancellationToken = default)
            where TNotification : INotification => Task.CompletedTask;
    }
}
