using System.Collections.Concurrent;
using System.Globalization;
using Bunit;
using CaeManager.Application.BusquedaGlobal.Commands.RegistrarUsoReciente;
using CaeManager.Application.BusquedaGlobal.Queries.BuscarGlobal;
using CaeManager.Application.BusquedaGlobal.Queries.ObtenerRecientes;
using CaeManager.Application.Tenants.Queries.ObtenerClientesAutorizados;
using CaeManager.Infrastructure.Identity;
using CaeManager.Web.Components.Layout;
using CaeManager.Web.Features.BusquedaGlobal;
using FluentAssertions;
using MediatR;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace CaeManager.Web.Tests;

/// <summary>
/// Grupo «Trabajadores de Empresas contratistas» de la paleta: qué enseña, a dónde lleva, qué no guarda y cuándo no se pide.
/// El alcance de los datos lo prueba la consulta de Application, no esta clase.
/// </summary>
public class BuscadorGlobalTrabajadoresContratistasTests : BunitContext
{
    private const string Dni = "12345678Z";
    private static readonly Guid Trabajador = Guid.Parse("aaaaaaaa-1111-0000-0000-000000000001");
    private static readonly Guid Centro = Guid.Parse("bbbbbbbb-1111-0000-0000-000000000001");
    private static readonly string Destino = $"/inbound/centros/{Centro}?trabajador={Trabajador}";

    private readonly Mediador _mediador = new();
    private readonly Buscador _buscador = new();

    public BuscadorGlobalTrabajadoresContratistasTests() => JSInterop.Mode = JSRuntimeMode.Loose;

    [Theory]
    [InlineData("es-ES", "Trabajadores de Empresas contratistas", "Puede entrar hoy", "No puede entrar hoy")]
    [InlineData("ca-ES", "Treballadors d'Empreses contractistes", "Pot entrar avui", "No pot entrar avui")]
    public async Task Enseña_Trabajador_Empresa_y_Centro_y_si_puede_entrar_hoy(string idioma, string grupo, string puede, string noPuede)
    {
        var anterior = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(idioma);
            var cut = await AbrirAsync();
            _buscador.Respuesta = new([Fila(true), Fila(false)], HayMas: false);

            await EscribirAsync(cut, "pilar");

            cut.Find(".buscador-grupo").GetAttribute("aria-label").Should().Be(grupo);
            cut.FindAll(".buscador-item-titulo").Take(2).Select(t => t.TextContent).Should().Equal("Pilar Sanjuán", "Pilar Sanjuán");
            cut.FindAll(".buscador-item-subtitulo").Take(2).Select(t => t.TextContent)
                .Should().Equal($"Montajes Moncayo · Planta Norte · {puede}", $"Montajes Moncayo · Planta Norte · {noPuede}");
            cut.FindAll(".buscador-aviso-grupo").Should().BeEmpty();
        }
        finally { CultureInfo.CurrentUICulture = anterior; }
    }

    [Theory]
    [InlineData("pilar")]
    [InlineData(Dni)]
    public async Task Abre_la_ficha_del_Centro_solo_con_identificadores_y_no_se_guarda_en_recientes(string termino)
    {
        var cut = await AbrirAsync();
        await EscribirAsync(cut, termino);
        cut.FindAll("a.buscador-item")[0].GetAttribute("href").Should().Be(Destino);

        await cut.Find("input.buscador-input").KeyDownAsync(new KeyboardEventArgs { Key = "Enter" });

        Services.GetRequiredService<NavigationManager>().Uri.Should().EndWith(Destino).And.NotContain(Dni).And.NotContain("Pilar");
        _mediador.Enviados.OfType<RegistrarUsoRecienteCommand>().Should().BeEmpty();
    }

    [Fact]
    public async Task Va_en_su_propio_grupo_despues_de_los_Trabajadores_de_la_otra_parte_y_no_ofrece_crear_a_quien_ya_existe()
    {
        var cut = await AbrirAsync();
        await EscribirAsync(cut, "pilar");
        cut.Markup.Should().NotContain("Crear trabajador");

        _mediador.Resultado = Resultado(new ItemBusquedaDto(Guid.NewGuid(), "Pilar Propia", "Obras del Ebro", $"/trabajadores/{Guid.NewGuid()}"));
        await EscribirAsync(cut, "pilar ");
        cut.FindAll(".buscador-grupo-titulo").Select(t => t.TextContent).Take(2)
            .Should().Equal("Entidades", "Trabajadores de Empresas contratistas");
        await EscribirAsync(cut, Dni);
        cut.FindAll(".buscador-grupo-titulo").Select(t => t.TextContent).Take(2)
            .Should().Equal("Trabajador", "Trabajadores de Empresas contratistas");
    }

    [Fact]
    public async Task Si_hay_mas_lo_dice_sin_enlace()
    {
        var cut = await AbrirAsync();
        _buscador.Respuesta = _buscador.Respuesta with { HayMas = true };

        await EscribirAsync(cut, "pilar");

        cut.Find(".buscador-aviso-grupo").TextContent.Should().StartWith("Hay más coincidencias.");
        cut.FindAll("a.buscador-ver-mas").Should().BeEmpty();
    }

    [Fact]
    public async Task Sin_la_linea_contratada_ni_siquiera_se_pregunta()
    {
        var sinLinea = await AbrirAsync(linea: false);
        await EscribirAsync(sinLinea, "pilar");

        _buscador.Terminos.Should().BeEmpty();
        sinLinea.Markup.Should().NotContain("Sanjuán");
    }

    [Theory]
    [InlineData("es-ES", "pilar", "Trabajadores de Empresas contratistas", "No se han podido consultar y puede que falten resultados.")]
    [InlineData("es-ES", Dni, "Trabajadores de Empresas contratistas", "No se han podido consultar y puede que falten resultados.")]
    [InlineData("ca-ES", "pilar", "Treballadors d'Empreses contractistes", "No s'han pogut consultar i pot ser que faltin resultats.")]
    public async Task Un_fallo_no_se_enseña_como_sin_resultados_ni_tumba_lo_que_si_se_encontro(
        string idioma, string termino, string grupo, string aviso)
    {
        var anterior = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(idioma);
            var cut = await AbrirAsync();
            _buscador.Fallo = new InvalidOperationException("fallo de prueba");

            await EscribirAsync(cut, termino);
            cut.Find(".buscador-mensaje-error").TextContent.Should().Contain("No se pudo completar la búsqueda");

            _mediador.Resultado = Resultado(new ItemBusquedaDto(Guid.NewGuid(), "Pilar Propia", "Obras del Ebro", $"/trabajadores/{Guid.NewGuid()}"));
            await EscribirAsync(cut, termino + " ");
            cut.FindAll(".buscador-mensaje-error").Should().BeEmpty();
            cut.Find(".buscador-item-titulo").TextContent.Should().Be("Pilar Propia");
            var fallido = cut.FindAll(".buscador-grupo").Should().ContainSingle(g => g.GetAttribute("aria-label") == grupo).Subject;
            fallido.QuerySelectorAll("a").Should().BeEmpty();
            fallido.QuerySelector(".buscador-aviso-grupo")!.TextContent.Should().StartWith(aviso).And.NotContain("fallo de prueba");

            _buscador.Fallo = null;
            await EscribirAsync(cut, termino);
            cut.FindAll(".buscador-aviso-grupo").Should().BeEmpty();
        }
        finally { CultureInfo.CurrentUICulture = anterior; }
    }

    [Fact]
    public async Task Con_el_fallo_no_se_ofrece_crear_al_Trabajador_y_el_teclado_salta_el_grupo_sin_filas()
    {
        var cut = await AbrirAsync();
        _buscador.Fallo = new InvalidOperationException("fallo de prueba");
        _mediador.Resultado = new([], [new ItemBusquedaDto(Guid.NewGuid(), "Pilar Centro", null, $"/centros/{Guid.NewGuid()}")], [], []);

        await EscribirAsync(cut, "pilar");
        cut.Markup.Should().Contain("Crear empresa").And.NotContain("Crear trabajador");

        await cut.InvokeAsync(() => cut.Instance.SaltarGrupoDesdeJs(retroceder: false));
        cut.Find("a.buscador-item-seleccionado").TextContent.Should().Contain("Crear empresa");
    }
    [Fact]
    public async Task Cerrar_la_paleta_cancela_la_busqueda_en_curso()
    {
        var cut = await AbrirAsync();
        _buscador.Espera = new TaskCompletionSource<TrabajadoresConAccesoEncontrados>();
        var escritura = EscribirAsync(cut, "pilar");
        await _buscador.Llamada.Task.WaitAsync(TimeSpan.FromSeconds(10));

        await cut.Find("input.buscador-input").KeyDownAsync(new KeyboardEventArgs { Key = "Escape" });

        await escritura.WaitAsync(TimeSpan.FromSeconds(10));
        _buscador.Token.IsCancellationRequested.Should().BeTrue();
    }

    private static TrabajadorConAccesoEncontrado Fila(bool puede) =>
        new(Trabajador, Centro, "Pilar Sanjuán", "Montajes Moncayo", "Planta Norte", puede);

    private static ResultadoBusquedaGlobalDto Resultado(params ItemBusquedaDto[] trabajadores) => new([], [], trabajadores, []);

    private static Task EscribirAsync(IRenderedComponent<BuscadorGlobal> cut, string termino) =>
        cut.Find("input.buscador-input").InputAsync(termino);

    private async Task<IRenderedComponent<BuscadorGlobal>> AbrirAsync(bool linea = true)
    {
        this.ConRolDeEscritura(Roles.GestorCae);
        Services.AddScoped<IMediator>(_ => _mediador);
        Services.AddScoped<BusquedaGlobalService>();
        Services.AddScoped<CaeManager.Application.Common.ITenantActual, TenantActualDePaletaFalso>();
        Services.AddScoped<IBuscadorTrabajadoresConAcceso>(_ => _buscador);
        Services.AddScoped<ILineaInboundVigente>(_ => new Linea(linea));
        var cut = Render<BuscadorGlobal>();
        await cut.InvokeAsync(() => cut.Instance.AbrirDesdeJs());
        return cut;
    }

    private sealed class Linea(bool vigente) : ILineaInboundVigente
    {
        public Task<bool> EstaVigenteAsync(CancellationToken cancellationToken = default) => Task.FromResult(vigente);
    }

    private sealed class Buscador : IBuscadorTrabajadoresConAcceso
    {
        public TrabajadoresConAccesoEncontrados Respuesta { get; set; } = new([Fila(true)], HayMas: false);
        public Exception? Fallo { get; set; }
        public TaskCompletionSource<TrabajadoresConAccesoEncontrados>? Espera { get; set; }
        public TaskCompletionSource Llamada { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public ConcurrentQueue<string> Terminos { get; } = [];
        public CancellationToken Token { get; private set; }

        public Task<TrabajadoresConAccesoEncontrados> BuscarAsync(string termino, CancellationToken cancellationToken)
        {
            Terminos.Enqueue(termino);
            Token = cancellationToken;
            Llamada.TrySetResult();
            return Fallo is not null ? Task.FromException<TrabajadoresConAccesoEncontrados>(Fallo) : Espera?.Task ?? Task.FromResult(Respuesta);
        }
    }

    private sealed class Mediador : IMediator
    {
        public ConcurrentQueue<object> Enviados { get; } = [];
        public ResultadoBusquedaGlobalDto Resultado { get; set; } = BuscadorGlobalTrabajadoresContratistasTests.Resultado();

        public Task<TResponse> Send<TResponse>(IRequest<TResponse> request, CancellationToken cancellationToken = default)
        {
            Enviados.Enqueue(request);
            return Task.FromResult((TResponse)(request switch
            {
                ObtenerRecientesQuery => (object)Array.Empty<ItemRecienteDto>(),
                ObtenerClientesAutorizadosQuery => Array.Empty<ClienteAutorizadoDto>(),
                BuscarGlobalQuery => Resultado,
                _ => throw new NotSupportedException(request.GetType().Name)
            }));
        }

        public Task Send<TRequest>(TRequest request, CancellationToken cancellationToken = default) where TRequest : IRequest =>
            throw new NotSupportedException();
        public Task<object?> Send(object request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public IAsyncEnumerable<TResponse> CreateStream<TResponse>(IStreamRequest<TResponse> request, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public IAsyncEnumerable<object?> CreateStream(object request, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public Task Publish(object notification, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task Publish<TNotification>(TNotification notification, CancellationToken cancellationToken = default)
            where TNotification : INotification => Task.CompletedTask;
    }
}
