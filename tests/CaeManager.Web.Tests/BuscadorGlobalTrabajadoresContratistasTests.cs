using System.Collections.Concurrent;
using System.Globalization;
using Bunit;
using CaeManager.Application.BusquedaGlobal.Commands.RegistrarUsoReciente;
using CaeManager.Application.BusquedaGlobal.Queries.BuscarGlobal;
using CaeManager.Application.BusquedaGlobal.Queries.ObtenerRecientes;
using CaeManager.Application.Inbound.ContratosAcceso.AptosHoy;
using CaeManager.Application.Tenants.Queries.ObtenerClientesAutorizados;
using CaeManager.Infrastructure.Identity;
using CaeManager.Web.Components.Layout;
using CaeManager.Web.Features.BusquedaGlobal;
using CaeManager.Web.Features.Inbound.CentroInbound;
using CaeManager.Web.Features.Inbound.CentroInbound.Recursos;
using CaeManager.Web.Features.Inbound.ContratosAcceso.Recursos;
using FluentAssertions;
using MediatR;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Localization;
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
    [InlineData("es-ES", "Trabajadores de Empresas contratistas")]
    [InlineData("ca-ES", "Treballadors d'Empreses contractistes")]
    public async Task Enseña_Trabajador_Empresa_y_Centro_y_su_estado(string idioma, string grupo)
    {
        var anterior = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(idioma);
            var cut = await AbrirAsync();
            _buscador.Respuesta = new([Fila(), Fila("No apto para el acceso")], HayMas: false);

            await EscribirAsync(cut, "pilar");

            cut.Find(".buscador-grupo").GetAttribute("aria-label").Should().Be(grupo);
            cut.FindAll(".buscador-item-titulo").Take(2).Select(t => t.TextContent).Should().Equal("Pilar Sanjuán", "Pilar Sanjuán");
            cut.FindAll(".buscador-item-subtitulo").Take(2).Select(t => t.TextContent)
                .Should().Equal("Apto para el acceso · Montajes Moncayo · Planta Norte", "No apto para el acceso · Montajes Moncayo · Planta Norte");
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

    [Theory]
    [InlineData("es-ES", "pilar", "Hay más coincidencias. Escribe el nombre completo o búscalo en la ficha de su Centro.")]
    [InlineData("es-ES", Dni, "Hay más Centros con esta persona. Compruébalo en la ficha de cada Centro.")]
    [InlineData("ca-ES", Dni, "Hi ha més Centres amb aquesta persona. Comprova-ho a la fitxa de cada Centre.")]
    public async Task Si_hay_mas_lo_dice_sin_enlace_y_por_documento_no_pide_el_nombre(string idioma, string termino, string aviso)
    {
        var anterior = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(idioma);
            var cut = await AbrirAsync();
            _buscador.Respuesta = _buscador.Respuesta with { HayMas = true };

            await EscribirAsync(cut, termino);

            cut.Find(".buscador-aviso-grupo").TextContent.Should().Be(aviso);
            cut.FindAll("a.buscador-ver-mas").Should().BeEmpty();
        }
        finally { CultureInfo.CurrentUICulture = anterior; }
    }

    [Theory]
    [InlineData("es-ES", "pilar", true, "Hay demasiadas coincidencias para mirarlas todas y puede que falten resultados. Escribe un nombre más completo.")]
    [InlineData("ca-ES", "pilar", true, "Hi ha massa coincidències per mirar-les totes i pot ser que faltin resultats. Escriu un nom més complet.")]
    [InlineData("es-ES", Dni, false, "Busca por nombre: tu rol no permite buscar por DNI o NIE.")]
    [InlineData("ca-ES", Dni, false, "Cerca per nom: el teu rol no permet cercar per DNI o NIE.")]
    public async Task Sin_ninguna_fila_tambien_dice_que_falta_gente_por_mirar_o_que_se_busque_por_nombre(
        string idioma, string termino, bool incompleta, string aviso)
    {
        var anterior = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(idioma);
            var cut = await AbrirAsync();
            _buscador.Respuesta = new([], HayMas: false) { Incompleta = incompleta, SoloPorNombre = !incompleta };

            await EscribirAsync(cut, termino);

            cut.Find(".buscador-aviso-grupo").TextContent.Should().Be(aviso);
            cut.FindAll(".buscador-vacio").Should().BeEmpty();
            cut.Markup.Should().NotContain("Crear trabajador");
        }
        finally { CultureInfo.CurrentUICulture = anterior; }
    }

    [Fact]
    public async Task Escribir_antes_de_que_la_apertura_resuelva_los_destinos_espera_y_encuentra_al_Trabajador()
    {
        var resolucion = new TaskCompletionSource<bool>();
        var (cut, apertura) = await AbrirSinEsperarAsync(resolucion);

        var superada = EscribirAsync(cut, "pil");
        var escritura = EscribirAsync(cut, "pilar");
        await HastaAsync(() => _mediador.Enviados.OfType<BuscarGlobalQuery>().Any(q => q.Termino == "pilar"));

        _buscador.Terminos.Should().BeEmpty("sin saber si esta sesión puede abrir la ficha no se pregunta");
        cut.FindAll(".buscador-vacio").Should().BeEmpty("todavía no se sabe si hay resultados");
        cut.Find(".buscador-mensaje").TextContent.Should().Be("Buscando…");

        resolucion.SetResult(true);
        await Task.WhenAll(apertura, superada, escritura).WaitAsync(Plazo);

        _buscador.Terminos.Should().Equal("pilar");
        cut.Find(".buscador-item-titulo").TextContent.Should().Be("Pilar Sanjuán");
    }

    [Fact]
    public async Task Cerrar_antes_de_que_la_apertura_resuelva_los_destinos_cancela_la_busqueda_que_esperaba()
    {
        var resolucion = new TaskCompletionSource<bool>();
        var (cut, apertura) = await AbrirSinEsperarAsync(resolucion);
        var escritura = EscribirAsync(cut, "pilar");
        await HastaAsync(() => _mediador.Enviados.OfType<BuscarGlobalQuery>().Any());

        await cut.Find("input.buscador-input").KeyDownAsync(new KeyboardEventArgs { Key = "Escape" });
        await escritura.WaitAsync(Plazo);
        resolucion.SetResult(true);
        await apertura.WaitAsync(Plazo);

        _buscador.Terminos.Should().BeEmpty();
        cut.Markup.Should().NotContain("Sanjuán");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Si_los_destinos_no_se_resuelven_a_tiempo_se_trata_como_un_fallo_y_no_como_sin_resultados(bool hayOtros)
    {
        if (hayOtros)
            _mediador.Resultado = Resultado(new ItemBusquedaDto(Guid.NewGuid(), "Pilar Propia", "Obras del Ebro", $"/trabajadores/{Guid.NewGuid()}"));
        var (cut, _) = await AbrirSinEsperarAsync(new TaskCompletionSource<bool>(), tope: TimeSpan.FromMilliseconds(200));

        await EscribirAsync(cut, "pilar").WaitAsync(Plazo);

        cut.Find(".buscador-mensaje-error").TextContent.Should().Contain("No se pudo completar la búsqueda");
        _buscador.Terminos.Should().BeEmpty();
    }

    [Theory]
    [InlineData("es-ES", "Consultar en la ficha")]
    [InlineData("ca-ES", "Consulteu la fitxa")]
    public async Task El_estado_lleva_los_rotulos_de_Aptos_hoy_o_remite_a_la_ficha_del_Centro(string idioma, string consultar)
    {
        var anterior = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(idioma);
            Services.AddLocalization();
            var ficha = Services.GetRequiredService<IStringLocalizer<TextosCentroInbound>>();
            TrabajadorConAccesoDto Dto(EstadoAptitudInbound? estado) => new(Trabajador, Centro, "Pilar Sanjuán", null, "Planta Norte", estado);
            _mediador.ConAcceso = new([Dto(EstadoAptitudInbound.Apto), Dto(EstadoAptitudInbound.EnTolerancia), Dto(EstadoAptitudInbound.NoApto), Dto(null)], true)
            {
                Incompleta = true,
                SoloPorNombre = true
            };

            var encontrados = await new BuscadorTrabajadoresConAccesoConBackend(
                _mediador, Services.GetRequiredService<IStringLocalizer<TextosContratosAcceso>>(), ficha).BuscarAsync("pilar", default);

            encontrados.Trabajadores.Select(t => t.Estado).Should()
                .Equal(ficha["Apto"].Value, ficha["VencidoEnTolerancia"].Value, ficha["NoApto"].Value, consultar).And.OnlyHaveUniqueItems();
            (encontrados.HayMas, encontrados.Incompleta, encontrados.SoloPorNombre).Should().Be((true, true, true));
        }
        finally { CultureInfo.CurrentUICulture = anterior; }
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
            cut.FindAll(".buscador-vacio").Should().BeEmpty("un fallo no es «Sin resultados»");
            cut.Find(".buscador-aviso-grupo").TextContent.Should().StartWith(aviso);
            cut.Find("[role=status][data-aviso]").TextContent.Should().StartWith($"{grupo}: {aviso}", "el lector de pantalla también lo oye");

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
    public async Task El_fallo_no_tapa_los_destinos_de_Ir_a()
    {
        var cut = await AbrirAsync();
        _buscador.Fallo = new InvalidOperationException("fallo de prueba");

        await EscribirAsync(cut, "calendario");

        cut.FindAll(".buscador-item-titulo").Select(t => t.TextContent).Should().Contain(t => t.Contains("alendario"));
        cut.FindAll(".buscador-aviso-grupo").Should().ContainSingle();
        cut.FindAll(".buscador-mensaje-error").Should().BeEmpty();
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

    private static readonly TimeSpan Plazo = TimeSpan.FromSeconds(10);

    private static TrabajadorConAccesoEncontrado Fila(string estado = "Apto para el acceso") =>
        new(Trabajador, Centro, "Pilar Sanjuán", "Montajes Moncayo", "Planta Norte", estado);

    private static async Task HastaAsync(Func<bool> condicion)
    {
        using var limite = new CancellationTokenSource(Plazo);
        while (!condicion())
            await Task.Delay(10, limite.Token);
    }

    private static ResultadoBusquedaGlobalDto Resultado(params ItemBusquedaDto[] trabajadores) => new([], [], trabajadores, []);

    private static Task EscribirAsync(IRenderedComponent<BuscadorGlobal> cut, string termino) =>
        cut.Find("input.buscador-input").InputAsync(termino);

    private async Task<IRenderedComponent<BuscadorGlobal>> AbrirAsync(bool linea = true)
    {
        var (cut, apertura) = await AbrirSinEsperarAsync(Task.FromResult(linea));
        await apertura;
        return cut;
    }

    private Task<(IRenderedComponent<BuscadorGlobal> Cut, Task Apertura)> AbrirSinEsperarAsync(
        TaskCompletionSource<bool> linea, TimeSpan? tope = null) => AbrirSinEsperarAsync(linea.Task, tope);

    private async Task<(IRenderedComponent<BuscadorGlobal> Cut, Task Apertura)> AbrirSinEsperarAsync(Task<bool> linea, TimeSpan? tope = null)
    {
        this.ConRolDeEscritura(Roles.GestorCae);
        Services.AddScoped<IMediator>(_ => _mediador);
        Services.AddScoped<BusquedaGlobalService>();
        Services.AddScoped<CaeManager.Application.Common.ITenantActual, TenantActualDePaletaFalso>();
        Services.AddScoped<IBuscadorTrabajadoresConAcceso>(_ => _buscador);
        Services.AddScoped<ILineaInboundVigente>(_ => new Linea(linea));
        var cut = Render<BuscadorGlobal>(p =>
        {
            if (tope is { } maximo)
                p.Add(c => c.TiempoMaximoBusqueda, maximo);
        });
        var apertura = cut.InvokeAsync(() => cut.Instance.AbrirDesdeJs());
        await HastaAsync(() => cut.FindAll("input.buscador-input").Count > 0);
        return (cut, apertura);
    }

    private sealed class Linea(Task<bool> vigente) : ILineaInboundVigente
    {
        public Task<bool> EstaVigenteAsync(CancellationToken cancellationToken = default) => vigente;
    }

    private sealed class Buscador : IBuscadorTrabajadoresConAcceso
    {
        public TrabajadoresConAccesoEncontrados Respuesta { get; set; } = new([Fila()], HayMas: false);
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
        public TrabajadoresConAccesoDto ConAcceso { get; set; } = TrabajadoresConAccesoDto.Vacio;
        public ResultadoBusquedaGlobalDto Resultado { get; set; } = BuscadorGlobalTrabajadoresContratistasTests.Resultado();

        public Task<TResponse> Send<TResponse>(IRequest<TResponse> request, CancellationToken cancellationToken = default)
        {
            Enviados.Enqueue(request);
            return Task.FromResult((TResponse)(request switch
            {
                ObtenerRecientesQuery => (object)Array.Empty<ItemRecienteDto>(),
                ObtenerClientesAutorizadosQuery => Array.Empty<ClienteAutorizadoDto>(),
                BuscarGlobalQuery => Resultado,
                BuscarTrabajadoresConAccesoQuery => ConAcceso,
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
