using System.Globalization;
using System.Reflection;
using Bunit;
using CaeManager.Application.Inbound.AccesoFisico.Presentes;
using CaeManager.Application.Inbound.AccesoFisico.Registrar;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.ControlAcceso.Queries.ObtenerMisCentrosDeControlAcceso;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.AccesoFisico;
using CaeManager.Infrastructure.Identity;
using CaeManager.Web.Components.DesignSystem;
using CaeManager.Web.Features.Inbound.AccesoFisico.Pages;
using FluentAssertions;
using MediatR;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.JSInterop;

namespace CaeManager.Web.Tests.Inbound.AccesoFisico;

/// <summary>
/// Quién está dentro de un Centro y salida sin carné (decisión del 2026-12-24). La denegación real (Centro ajeno, sin capacidad, dos
/// puestos a la vez) está en el backend y la fijan <c>ObtenerPresentesAhoraQueryTests</c> y <c>RegistrarAccesoBajoRuntimeTests</c>:
/// aquí se prueba lo que la página hace con cada respuesta. En particular, que nunca dice «No hay nadie dentro» sin saberlo.
/// </summary>
public class PresentesEnPorteriaTests : BunitContext
{
    private static readonly Guid CentroId = Guid.Parse("bbbbbbbb-0000-0000-0000-000000000051");
    private static readonly Guid OtroCentroId = Guid.Parse("bbbbbbbb-0000-0000-0000-000000000052");
    private static readonly Guid EntradaLucia = Guid.Parse("cccccccc-0000-0000-0000-000000000051");
    private static readonly Guid EntradaPau = Guid.Parse("cccccccc-0000-0000-0000-000000000052");
    private static readonly TimeSpan Plazo = TimeSpan.FromSeconds(5);
    private const string Modulo = "./js/descarga-pdf-unido.js";

    // El módulo de descarga, a mano: bUnit no deja retener una llamada que devuelve otra referencia de JavaScript.
    private sealed class ModuloDeDescarga : IJSObjectReference
    {
        public List<(string Identificador, object?[] Argumentos)> Preparadas { get; } = [];
        public List<(string Nombre, object? Seccion)> Guardadas { get; } = [];
        /// <summary>Si se fija, la transferencia del fichero al navegador espera a que el test la suelte.</summary>
        public TaskCompletionSource? Retener { get; set; }

        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, object?[]? args) =>
            InvokeAsync<TValue>(identifier, CancellationToken.None, args);

        public async ValueTask<TValue> InvokeAsync<TValue>(string identifier, CancellationToken cancellationToken, object?[]? args)
        {
            Preparadas.Add((identifier, args!));
            if (Retener is { } retenida)
                await retenida.Task;
            if (identifier == "prepararFichero")
                return (TValue)(object)new FicheroPreparado(this);
            // Una descarga en un solo paso guardaría en cuanto llegara el fichero, haya cambiado o no la pantalla.
            Guardadas.Add(((string)args![0]!, null));
            return default!;
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;

        private sealed class FicheroPreparado(ModuloDeDescarga modulo) : IJSObjectReference
        {
            public ValueTask<TValue> InvokeAsync<TValue>(string identifier, object?[]? args) =>
                InvokeAsync<TValue>(identifier, CancellationToken.None, args);

            public ValueTask<TValue> InvokeAsync<TValue>(string identifier, CancellationToken cancellationToken, object?[]? args)
            {
                if (identifier != "descargar" || args is not [string nombre, var seccion])
                    throw new InvalidOperationException(identifier);
                modulo.Guardadas.Add((nombre, seccion));
                return ValueTask.FromResult(default(TValue)!);
            }

            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }

    private sealed class JsConModuloDeDescarga(IJSRuntime resto, ModuloDeDescarga modulo) : IJSRuntime
    {
        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, object?[]? args) =>
            InvokeAsync<TValue>(identifier, CancellationToken.None, args);

        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, CancellationToken cancellationToken, object?[]? args) =>
            identifier == "import" && args is [Modulo]
                ? ValueTask.FromResult((TValue)(object)modulo)
                : resto.InvokeAsync<TValue>(identifier, cancellationToken, args);
    }

    private sealed class MediadorDePrueba : IMediator
    {
        public List<object> Peticiones { get; } = [];
        public Func<Guid, PresentesAhoraDto> Presentes { get; set; } = _ => Lista(Lucia(), Pau());
        public IReadOnlyList<CentroDeControlAccesoDto> MisCentros { get; set; } = [new(CentroId, "Planta Zaragoza Norte")];
        public Func<Result<RegistroAccesoDto>> Salida { get; set; } = () => Result.Exito(
            new RegistroAccesoDto(Guid.NewGuid(), TipoRegistroAcceso.Salida, VeredictoRegistroAcceso.NoAutorizado, SalioEnUtc, false));
        public Func<ListaEvacuacionDto?> Evacuacion { get; set; } = () => new(SalioEnUtc, 2, "Lucía\r\n"u8.ToArray());

        /// <summary>Si se fija, la primera petición que cumpla el predicado espera a que el test la suelte.</summary>
        public (Func<object, bool> Cual, TaskCompletionSource Suelta)? Retener { get; set; }

        public async Task<TResponse> Send<TResponse>(IRequest<TResponse> request, CancellationToken cancellationToken = default)
        {
            await Task.Yield();
            lock (Peticiones)
                Peticiones.Add(request);
            if (Retener is { } retenida && retenida.Cual(request))
            {
                Retener = null;
                await retenida.Suelta.Task;
            }
            return (TResponse)(request switch
            {
                ObtenerPresentesAhoraEnPorteriaQuery q => (object)Presentes(q.CentroId),
                ObtenerMisCentrosDeControlAccesoQuery => MisCentros,
                RegistrarSalidaManualCommand => Salida(),
                ObtenerListaEvacuacionEnPorteriaQuery => Evacuacion()!,
                _ => throw new NotSupportedException($"Petición no prevista en este test: {request.GetType().Name}."),
            });
        }

        public Task Send<TRequest>(TRequest request, CancellationToken cancellationToken = default) where TRequest : IRequest => throw new NotSupportedException();
        public Task<object?> Send(object request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public IAsyncEnumerable<TResponse> CreateStream<TResponse>(IStreamRequest<TResponse> request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public IAsyncEnumerable<object?> CreateStream(object request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task Publish(object notification, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task Publish<TNotification>(TNotification notification, CancellationToken cancellationToken = default) where TNotification : INotification => Task.CompletedTask;
    }

    // Las 14:30 UTC de un día de diciembre son las 15:30 en hora peninsular.
    private static readonly DateTime SalioEnUtc = new(2026, 12, 24, 14, 30, 0, DateTimeKind.Utc);
    private static readonly DateTime HoyALasOcho = DiaDeNegocio.InicioEnUtc(DiaDeNegocio.Hoy()).AddHours(8);

    private readonly MediadorDePrueba _mediador = new();
    private readonly ModuloDeDescarga _modulo = new();
    private readonly BunitJSModuleInterop _moduloConexion;
    // Las 12:00 UTC del 4 de octubre son las 14:00 en hora peninsular.
    private readonly RelojManual _reloj = new();

    public PresentesEnPorteriaTests()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        Services.AddSingleton<IJSRuntime>(new JsConModuloDeDescarga(JSInterop.JSRuntime, _modulo));
        _moduloConexion = JSInterop.SetupModule("./js/lista-sin-conexion.js");
        _moduloConexion.Mode = JSRuntimeMode.Loose;
        Services.AddLocalization();
        this.ConRolDeEscritura(Roles.ControlAcceso);
        Services.AddScoped<IMediator>(_ => _mediador);
        Services.AddScoped<CaeManager.Web.Components.DesignSystem.ToastService>();
        Services.AddScoped<CaeManager.Application.Common.ITenantActual>(_ => new SeleccionEmpresaGestionadaDePrueba());
    }

    private static PresenteAhoraDto Lucia(DateTime? entradaUtc = null) =>
        new("Lucía Ferrer Gil", Guid.NewGuid(), "Montajes Moncayo S.L.", entradaUtc ?? HoyALasOcho) { EntradaParaSalidaManualId = EntradaLucia };

    private static PresenteAhoraDto Pau() =>
        new("Pau Serra Vidal", Guid.NewGuid(), "Neteges Àrea S.L.", HoyALasOcho) { EntradaParaSalidaManualId = EntradaPau };

    private static PresentesAhoraDto Lista(params PresenteAhoraDto[] presentes) =>
        new(CentroId, "Planta Zaragoza Norte", presentes.Length, [], presentes);

    // La respuesta del servidor sin permiso o con el Centro de baja: total 0 y sin nombre.
    private static PresentesAhoraDto SinCentro() => new(CentroId, null, 0, [], []);

    private async Task<IRenderedComponent<PresentesEnPorteria>> AbrirAsync()
    {
        var cut = Render<PresentesEnPorteria>(p => p.Add(c => c.CentroId, CentroId));
        await cut.WaitForStateAsync(() => !cut.Markup.Contains("esqueleto"), Plazo);
        return cut;
    }

    private static async Task<IRenderedComponent<PresentesEnPorteria>> ElegirAsync(IRenderedComponent<PresentesEnPorteria> cut)
    {
        await cut.FindAll("[data-accion=elegir-persona]")[0].ClickAsync(new());
        cut.WaitForElement("[data-pieza=presentes-confirmar]", Plazo);
        return cut;
    }

    private List<T> Enviadas<T>()
    {
        lock (_mediador.Peticiones)
            return _mediador.Peticiones.OfType<T>().ToList();
    }

    private static string[] Nombres(IRenderedComponent<PresentesEnPorteria> cut) =>
        cut.FindAll("[data-pieza=presentes-lista] [data-dato=nombre]").Select(n => n.TextContent).ToArray();

    private static async Task EnCulturaAsync(string cultura, Func<Task> prueba)
    {
        var (anterior, anteriorUi) = (CultureInfo.CurrentCulture, CultureInfo.CurrentUICulture);
        try
        {
            var info = CultureInfo.GetCultureInfo(cultura);
            (CultureInfo.CurrentCulture, CultureInfo.CurrentUICulture) = (info, info);
            await prueba();
        }
        finally
        {
            (CultureInfo.CurrentCulture, CultureInfo.CurrentUICulture) = (anterior, anteriorUi);
        }
    }

    [Fact]
    public async Task La_lista_dice_quien_esta_dentro_con_su_Empresa_y_su_hora_y_ningun_dato_mas()
    {
        var cut = await AbrirAsync();

        Enviadas<ObtenerPresentesAhoraEnPorteriaQuery>().Should().ContainSingle().Which.CentroId.Should().Be(CentroId);
        cut.Find("h1").TextContent.Should().Contain("Dentro ahora");
        cut.Find(".cabecera-listado-contador").TextContent.Should().Be("2");
        Nombres(cut).Should().Equal("Lucía Ferrer Gil", "Pau Serra Vidal");
        var fila = cut.Find(".presentes-fila");
        fila.QuerySelectorAll("[data-dato]").Select(d => (d.GetAttribute("data-dato"), d.TextContent)).Should().Equal(
            ("nombre", "Lucía Ferrer Gil"), ("empresa", "Montajes Moncayo S.L."), ("entrada", "Entró hoy, a las 08:00"));
        var boton = fila.QuerySelectorAll("button").Should().ContainSingle("la fila tiene una sola acción").Which;
        boton.GetAttribute("aria-label").Should().Be("Registrar salida de Lucía Ferrer Gil");
        cut.Markup.Should().NotContain(EntradaLucia.ToString(), "el identificador de la entrada no se pinta");
    }

    [Theory]
    [InlineData("es-ES", 0, "Entró hoy, a las 08:00")]
    [InlineData("es-ES", 1, "Entró ayer, a las 08:00")]
    [InlineData("ca-ES", 0, "Ha entrat avui, a les 08:00")]
    [InlineData("ca-ES", 1, "Va entrar ahir, a les 08:00")]
    [InlineData("es-ES", 3, "Entró el {0}, a las 08:00")]
    [InlineData("ca-ES", 3, "Va entrar el {0}, a les 08:00")]
    public Task Una_entrada_de_otro_dia_dice_de_que_dia_es(string cultura, int diasAtras, string esperado) => EnCulturaAsync(cultura, async () =>
    {
        var dia = DiaDeNegocio.Hoy().AddDays(-diasAtras);
        _mediador.Presentes = _ => Lista(Lucia(DiaDeNegocio.InicioEnUtc(dia).AddHours(8)));

        var cut = await AbrirAsync();

        cut.Find("[data-dato=entrada]").TextContent.Should().Be(
            string.Format(CultureInfo.InvariantCulture, esperado, dia.ToString("dd/MM/yyyy", CultureInfo.InvariantCulture)));
    });

    [Theory]
    [InlineData("lucia", "Lucía Ferrer Gil")]
    [InlineData("FERRER", "Lucía Ferrer Gil")]
    [InlineData("gil lucia", "Lucía Ferrer Gil")]
    [InlineData("  area ", "Pau Serra Vidal")]
    public async Task Busca_por_nombre_o_Empresa_en_lo_ya_recibido_sin_mirar_tildes_ni_mayusculas(string texto, string encontrado)
    {
        var cut = await AbrirAsync();

        cut.Find("input[type=search]").Input(texto);

        cut.WaitForAssertion(() => Nombres(cut).Should().Equal(encontrado), Plazo);
        cut.Find(".cabecera-listado-contador").TextContent.Should().Be("2", "el total es el del Centro, no el de la búsqueda");
        Enviadas<ObtenerPresentesAhoraEnPorteriaQuery>().Should().ContainSingle("buscar no vuelve a pedir la lista");
    }

    [Fact]
    public async Task Sin_coincidencias_dice_que_no_consta_dentro_y_no_que_no_haya_nadie()
    {
        var cut = await AbrirAsync();

        cut.Find("input[type=search]").Input("Zutano");

        cut.WaitForAssertion(() => cut.Find("[data-pieza=presentes-no-consta]").TextContent.Should().Contain("No consta dentro"), Plazo);
        cut.Markup.Should().NotContain("No hay nadie dentro");
        cut.FindAll("[data-accion=descargar-evacuacion]").Should().ContainSingle("la lista de evacuación es la del Centro entero");
    }

    [Fact]
    public async Task Tocar_a_la_persona_pide_confirmacion_y_la_salida_lleva_el_Centro_de_la_ruta_y_su_entrada()
    {
        var cut = await ElegirAsync(await AbrirAsync());

        cut.Find("h1").TextContent.Should().Contain("Salida sin carné");
        cut.Find("h2").TextContent.Should().Be("¿Sale esta persona?");
        cut.FindAll("[data-pieza=presentes-confirmar] [data-dato]").Select(d => d.TextContent).Should().Equal(
            "Lucía Ferrer Gil", "Montajes Moncayo S.L.", "Entró hoy, a las 08:00");
        cut.FindAll("input, textarea, select").Should().BeEmpty("no se pide motivo ni ningún otro dato");
        Enviadas<RegistrarSalidaManualCommand>().Should().BeEmpty("tocar a la persona todavía no registra nada");

        await cut.Find("[data-accion=registrar-salida-sin-carne]").ClickAsync(new());

        cut.WaitForAssertion(() => cut.Find("[data-pieza=presentes-resultado]").TextContent
            .Should().Contain("Salida registrada").And.Contain("Lucía Ferrer Gil · 15:30"), Plazo);
        Enviadas<RegistrarSalidaManualCommand>().Should().Equal(new RegistrarSalidaManualCommand(CentroId, EntradaLucia));

        // Al volver, la lista se pide otra vez: la persona ya no está en ella.
        _mediador.Presentes = _ => Lista(Pau());
        await cut.Find("[data-accion=volver-a-la-lista]").ClickAsync(new());
        cut.WaitForAssertion(() => Nombres(cut).Should().Equal("Pau Serra Vidal"), Plazo);
        Enviadas<ObtenerPresentesAhoraEnPorteriaQuery>().Should().HaveCount(2);
    }

    [Fact]
    public async Task Volver_sin_confirmar_no_registra_nada()
    {
        var cut = await ElegirAsync(await AbrirAsync());

        await cut.Find("[data-accion=volver-sin-registrar]").ClickAsync(new());

        cut.WaitForAssertion(() => Nombres(cut).Should().HaveCount(2), Plazo);
        Enviadas<RegistrarSalidaManualCommand>().Should().BeEmpty();
    }

    [Fact]
    public async Task Un_doble_toque_en_confirmar_registra_una_sola_salida()
    {
        var suelta = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _mediador.Retener = (r => r is RegistrarSalidaManualCommand, suelta);
        var cut = await ElegirAsync(await AbrirAsync());
        var manejador = typeof(PresentesEnPorteria).GetMethod("RegistrarSalidaAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;
        Task Tocar() => cut.InvokeAsync(() => (Task)manejador.Invoke(cut.Instance, [])!);

        // El segundo toque puede llegar al servidor antes de que el navegador reciba el botón deshabilitado: se invoca el manejador.
        var primero = cut.Find("[data-accion=registrar-salida-sin-carne]").ClickAsync(new());
        await Tocar();
        cut.WaitForAssertion(() => cut.Find("[data-accion=registrar-salida-sin-carne]").HasAttribute("disabled").Should().BeTrue(), Plazo);
        suelta.SetResult();
        await primero;
        await Tocar();

        Enviadas<RegistrarSalidaManualCommand>().Should().ContainSingle();
        cut.Find("[data-pieza=presentes-resultado]").GetAttribute("data-resultado").Should().Be("Registrada");
    }

    [Fact]
    public async Task Si_otro_puesto_ya_cerro_la_entrada_lo_dice_con_la_lista_ya_actualizada()
    {
        var cut = await ElegirAsync(await AbrirAsync());
        _mediador.Salida = () => Result.Fallo<RegistroAccesoDto>(RegistroAccesoErrores.SinEntradaAbierta);
        _mediador.Presentes = _ => Lista(Pau());

        await cut.Find("[data-accion=registrar-salida-sin-carne]").ClickAsync(new());

        cut.WaitForAssertion(() => cut.Find("[data-pieza=presentes-resultado]").TextContent
            .Should().Contain("La entrada seleccionada ya no está abierta").And.Contain("No se ha registrado otra salida para Lucía Ferrer Gil."), Plazo);
        Nombres(cut).Should().Equal("Pau Serra Vidal");
        Enviadas<ObtenerPresentesAhoraEnPorteriaQuery>().Should().HaveCount(2, "dice que la lista está actualizada: se ha vuelto a pedir");
    }

    [Theory]
    [InlineData("es-ES", false, "La entrada seleccionada ya no está abierta")]
    [InlineData("ca-ES", true, "L'entrada seleccionada ja no està oberta")]
    public Task Al_volver_a_entrar_se_ve_la_nueva_entrada_junto_al_aviso_de_la_anterior(
        string cultura, bool reconexion, string aviso) => EnCulturaAsync(cultura, async () =>
    {
        var primera = Lucia();
        _mediador.Presentes = _ => Lista(primera, Pau());
        var cut = await AbrirAsync();
        cut.Find("input[type=search]").Input("lucia");
        cut.WaitForAssertion(() => Nombres(cut).Should().Equal("Lucía Ferrer Gil"), Plazo);
        await ElegirAsync(cut);
        var nuevaId = Guid.NewGuid();
        var nueva = primera with { EntradaUtc = HoyALasOcho.AddHours(1), EntradaParaSalidaManualId = nuevaId };
        _mediador.Presentes = _ => Lista(nueva, Pau());
        var registrar = _mediador.Salida;
        _mediador.Salida = () => Result.Fallo<RegistroAccesoDto>(RegistroAccesoErrores.SinEntradaAbierta);

        if (reconexion)
            (await VuelveLaConexionAsync(cut)).Should().BeTrue();
        else
            await cut.Find("[data-accion=registrar-salida-sin-carne]").ClickAsync(new());

        cut.WaitForAssertion(() => cut.Find("[data-pieza=presentes-resultado]").TextContent.Should().Contain(aviso), Plazo);
        Nombres(cut).Should().Equal("Lucía Ferrer Gil", "Pau Serra Vidal");
        cut.Find("[data-pieza=presentes-lista] [data-dato=entrada]").TextContent.Should().Contain("09:00");
        Enviadas<RegistrarSalidaManualCommand>().Should().HaveCount(reconexion ? 0 : 1);
        _mediador.Salida = registrar;
        await ElegirAsync(cut);
        await cut.Find("[data-accion=registrar-salida-sin-carne]").ClickAsync(new());
        Enviadas<RegistrarSalidaManualCommand>().Last().Should().Be(new RegistrarSalidaManualCommand(CentroId, nuevaId));
    });

    [Fact]
    public async Task Si_la_lista_no_se_puede_actualizar_no_dice_que_lo_este()
    {
        var cut = await ElegirAsync(await AbrirAsync());
        _mediador.Salida = () => Result.Fallo<RegistroAccesoDto>(RegistroAccesoErrores.SinEntradaAbierta);
        _mediador.Presentes = _ => throw new HttpRequestException("corte de red simulado");

        await cut.Find("[data-accion=registrar-salida-sin-carne]").ClickAsync(new());

        cut.WaitForElement("[data-pieza=presentes-error]", Plazo);
        cut.FindAll("[data-pieza=presentes-resultado]").Should().BeEmpty();
        cut.FindAll("[data-pieza=presentes-lista]").Should().BeEmpty();
        cut.Markup.Should().NotContain("ya está actualizada");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Sin_saber_si_se_registro_manda_a_mirar_la_lista_antes_de_repetir(bool excepcion)
    {
        var cut = await ElegirAsync(await AbrirAsync());
        _mediador.Salida = () => excepcion
            ? throw new HttpRequestException("corte de red simulado")
            : Result.Fallo<RegistroAccesoDto>(RegistroAccesoErrores.ClaveYaUsada);

        await cut.Find("[data-accion=registrar-salida-sin-carne]").ClickAsync(new());

        cut.WaitForAssertion(() => cut.Find("[data-pieza=presentes-resultado]").TextContent
            .Should().Contain("No se ha podido confirmar la salida").And.Contain("si Lucía Ferrer Gil ya no aparece, su salida está registrada"), Plazo);
        cut.FindAll("[data-accion=registrar-salida-sin-carne]").Should().BeEmpty("no se ofrece repetir sin mirar antes la lista");
        await cut.Find("[data-accion=volver-a-la-lista]").ClickAsync(new());
        cut.WaitForAssertion(() => Enviadas<ObtenerPresentesAhoraEnPorteriaQuery>().Should().HaveCount(2), Plazo);
    }

    [Fact]
    public async Task Si_deja_de_tener_el_Centro_antes_de_confirmar_no_se_queda_ningun_nombre_en_pantalla()
    {
        var cut = await ElegirAsync(await AbrirAsync());
        _mediador.Salida = () => Result.Fallo<RegistroAccesoDto>(AutorizacionInboundErrores.SinCapacidad);

        await cut.Find("[data-accion=registrar-salida-sin-carne]").ClickAsync(new());

        cut.WaitForElement("[data-pieza=presentes-no-asignado]", Plazo);
        cut.Markup.Should().NotContain("Lucía").And.NotContain("Pau Serra").And.NotContain("Planta Zaragoza Norte");
    }

    // Una lista sin el nombre del Centro no es una lista vacía: el servidor no ha dicho quién hay dentro.
    [Theory]
    [InlineData("ajeno", "presentes-no-asignado")]
    [InlineData("cerrado", "presentes-centro-cerrado")]
    [InlineData("asignado", "presentes-error")]
    public async Task Una_lista_sin_Centro_nunca_dice_que_no_hay_nadie_dentro(string caso, string pieza)
    {
        _mediador.Presentes = _ => SinCentro();
        _mediador.MisCentros = caso switch
        {
            "ajeno" => [new(OtroCentroId, "Otra planta")],
            "cerrado" => [new(CentroId, "Planta Zaragoza Norte") { SoloSalida = true }],
            _ => [new(CentroId, "Planta Zaragoza Norte")],
        };

        var cut = await AbrirAsync();

        cut.FindAll($"[data-pieza={pieza}]").Should().ContainSingle();
        cut.Markup.Should().NotContain("No hay nadie dentro");
        cut.FindAll(".cabecera-listado-contador, [data-accion=descargar-evacuacion], [data-accion=elegir-persona]").Should().BeEmpty();
    }

    [Fact]
    public async Task Un_fallo_al_cargar_no_ensena_un_cero_y_deja_volver_a_intentarlo()
    {
        _mediador.Presentes = _ => throw new HttpRequestException("corte de red simulado");
        var cut = await AbrirAsync();

        cut.Find("[data-pieza=presentes-error]").TextContent.Should().Contain("No se ha podido comprobar");
        cut.FindAll(".cabecera-listado-contador").Should().BeEmpty();
        cut.Markup.Should().NotContain("No hay nadie dentro");

        _mediador.Presentes = _ => Lista(Lucia());
        await cut.Find("[data-accion=actualizar-lista]").ClickAsync(new());
        cut.WaitForAssertion(() => Nombres(cut).Should().Equal("Lucía Ferrer Gil"), Plazo);
    }

    [Theory]
    [InlineData("es-ES", "No hay nadie dentro")]
    [InlineData("ca-ES", "No hi ha ningú a dins")]
    public Task Con_el_Centro_vacio_lo_dice_y_no_ofrece_la_lista_de_evacuacion(string cultura, string titulo) => EnCulturaAsync(cultura, async () =>
    {
        _mediador.Presentes = _ => Lista();

        var cut = await AbrirAsync();

        cut.Find("[data-pieza=presentes-vacio] h3").TextContent.Should().Be(titulo);
        cut.Find(".cabecera-listado-contador").TextContent.Should().Be("0");
        cut.FindAll("[data-accion=descargar-evacuacion]").Should().BeEmpty();
    });

    [Fact]
    public async Task Una_entrada_que_no_admite_salida_manual_se_ve_pero_no_ofrece_accion()
    {
        _mediador.Presentes = _ => Lista(Lucia() with { EntradaParaSalidaManualId = null });

        var cut = await AbrirAsync();

        Nombres(cut).Should().Equal("Lucía Ferrer Gil");
        cut.FindAll("[data-accion=elegir-persona]").Should().BeEmpty();
    }

    [Fact]
    public async Task Descarga_la_lista_de_evacuacion_del_Centro_como_texto()
    {
        var cut = await AbrirAsync();

        await cut.Find("[data-accion=descargar-evacuacion]").ClickAsync(new());

        cut.WaitForAssertion(() => _modulo.Guardadas.Should().ContainSingle(), Plazo);
        var preparada = _modulo.Preparadas.Should().ContainSingle().Subject;
        preparada.Identificador.Should().Be("prepararFichero");
        preparada.Argumentos[0].Should().BeOfType<DotNetStreamReference>();
        preparada.Argumentos[1].Should().Be("text/plain; charset=utf-8");
        _modulo.Guardadas[0].Nombre.Should().Be("evacuacion-20261224-143000Z.txt");
        _modulo.Guardadas[0].Seccion.Should().BeOfType<ElementReference>("el navegador no guarda si la página ya no está");
        Enviadas<ObtenerListaEvacuacionEnPorteriaQuery>().Should().Equal(new ObtenerListaEvacuacionEnPorteriaQuery(CentroId));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Si_no_hay_lista_de_evacuacion_avisa_y_no_descarga_nada(bool excepcion)
    {
        _mediador.Evacuacion = () => excepcion ? throw new HttpRequestException("corte de red simulado") : null;
        var cut = await AbrirAsync();

        await cut.Find("[data-accion=descargar-evacuacion]").ClickAsync(new());

        cut.WaitForAssertion(() => cut.Find(".alerta-formulario").TextContent.Should().Contain("No se ha descargado la lista de evacuación"), Plazo);
        _modulo.Preparadas.Should().BeEmpty();
        Nombres(cut).Should().HaveCount(2, "el fallo de la descarga no quita la lista");
    }

    [Theory]
    [InlineData("otro Centro")]
    [InlineData("permiso retirado")]
    public async Task Una_descarga_en_curso_no_se_guarda_si_la_pantalla_deja_de_ser_la_que_la_pidio(string caso)
    {
        _mediador.Presentes = id => id == CentroId ? Lista(Lucia()) : new(OtroCentroId, "Otra planta", 1, [], [Pau()]);
        var cut = await AbrirAsync();
        var suelta = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _modulo.Retener = suelta;
        var pulsacion = cut.Find("[data-accion=descargar-evacuacion]").ClickAsync(new());
        cut.WaitForAssertion(() => _modulo.Preparadas.Should().ContainSingle(), Plazo);

        if (caso == "otro Centro")
        {
            cut.Render(p => p.Add(c => c.CentroId, OtroCentroId));
            cut.WaitForAssertion(() => Nombres(cut).Should().Equal("Pau Serra Vidal"), Plazo);
        }
        else
        {
            _mediador.Presentes = _ => SinCentro();
            _mediador.MisCentros = [];
            await cut.Find("[data-accion=actualizar-lista]").ClickAsync(new());
            cut.WaitForElement("[data-pieza=presentes-no-asignado]", Plazo);
        }

        suelta.SetResult();
        await pulsacion;

        _modulo.Guardadas.Should().BeEmpty();
        cut.FindAll(".alerta-formulario").Should().BeEmpty("no es un fallo de la descarga");
    }

    [Theory]
    [InlineData("Autorizacion.SoloLectura", "presentes-error")]
    [InlineData("Autorizacion.OperacionQueYaNoAutoriza", "presentes-error")]
    [InlineData("Contexto.SeleccionObsoleta", "presentes-error")]
    [InlineData("AutorizacionInbound.SinCapacidad", "presentes-no-asignado")]
    public async Task Un_rechazo_de_autorizacion_al_registrar_no_deja_ningun_nombre_ni_con_una_lectura_pendiente(string codigo, string pieza)
    {
        var cut = await ElegirAsync(await AbrirAsync());
        var suelta = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _mediador.Retener = (r => r is ObtenerPresentesAhoraEnPorteriaQuery, suelta);
        var anterior = VuelveLaConexionAsync(cut);
        _mediador.Salida = () => Result.Fallo<RegistroAccesoDto>(Error.Crear(codigo, "Denegado."));

        await cut.Find("[data-accion=registrar-salida-sin-carne]").ClickAsync(new());
        cut.WaitForElement($"[data-pieza={pieza}]", Plazo);
        suelta.SetResult();

        (await anterior).Should().BeFalse("la lectura pedida antes del rechazo no cuenta");
        cut.Markup.Should().NotContain("Lucía").And.NotContain("Pau Serra").And.Contain("La lista no se ha cargado");
        cut.FindAll("[data-pieza=presentes-resultado], [data-accion=descargar-evacuacion]").Should().BeEmpty();
    }

    [Fact]
    public async Task Un_bloqueo_comercial_no_se_trata_como_perdida_de_autorizacion()
    {
        var cut = await ElegirAsync(await AbrirAsync());
        _mediador.Salida = () => Result.Fallo<RegistroAccesoDto>(Error.Crear("Comercial.SoloLectura", "Solo lectura."));

        await cut.Find("[data-accion=registrar-salida-sin-carne]").ClickAsync(new());

        cut.WaitForElement("[data-resultado=SinConfirmar]", Plazo);
        NombresDeLaCopia(cut).Should().HaveCount(2);
    }

    [Theory]
    [InlineData("lectura", false)]
    [InlineData("lectura", true)]
    [InlineData("salida", true)]
    [InlineData("descarga", false)]
    public async Task Una_denegacion_del_servidor_retira_la_lista_no_la_deja_como_si_fuera_un_corte(string donde, bool excluido)
    {
        Exception Denegacion() => excluido ? new ActoExcluidoDelEncargoException("prueba") : new UnauthorizedAccessException();
        var cut = await AbrirAsync();

        if (donde == "lectura")
        {
            _mediador.Presentes = _ => throw Denegacion();
            await cut.Find("[data-accion=actualizar-lista]").ClickAsync(new());
        }
        else if (donde == "salida")
        {
            await ElegirAsync(cut);
            _mediador.Salida = () => throw Denegacion();
            await cut.Find("[data-accion=registrar-salida-sin-carne]").ClickAsync(new());
        }
        else
        {
            _mediador.Evacuacion = () => throw Denegacion();
            await cut.Find("[data-accion=descargar-evacuacion]").ClickAsync(new());
        }

        cut.WaitForElement("[data-pieza=presentes-error]", Plazo);
        cut.Markup.Should().NotContain("Lucía").And.NotContain("Pau Serra").And.Contain("La lista no se ha cargado");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Una_respuesta_de_otro_Centro_o_que_no_cuadra_no_sustituye_la_lista(bool otroCentro)
    {
        ConReloj();
        var cut = await AbrirAsync();
        _mediador.Presentes = _ => otroCentro
            ? new(OtroCentroId, "Otra planta", 1, [], [Pau()])
            : new(CentroId, "Planta Zaragoza Norte", 5, [], [Pau()]);

        await cut.Find("[data-accion=actualizar-lista]").ClickAsync(new());

        cut.WaitForAssertion(() => cut.Find("[data-pieza=presentes-aviso]").TextContent
            .Should().Contain("No se ha podido actualizar la lista."), Plazo);
        Nombres(cut).Should().Equal("Lucía Ferrer Gil", "Pau Serra Vidal");
        NombresDeLaCopia(cut).Should().Equal("Lucía Ferrer Gil", "Pau Serra Vidal");
        cut.Markup.Should().NotContain("Otra planta");
    }

    [Fact]
    public async Task Una_salida_que_vuelve_con_la_lista_ya_retirada_no_anuncia_nada()
    {
        var cut = await ElegirAsync(await AbrirAsync());
        var suelta = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _mediador.Retener = (r => r is RegistrarSalidaManualCommand, suelta);
        var pulsacion = cut.Find("[data-accion=registrar-salida-sin-carne]").ClickAsync(new());
        cut.WaitForAssertion(() => Enviadas<RegistrarSalidaManualCommand>().Should().ContainSingle(), Plazo);
        _mediador.Presentes = _ => SinCentro();
        _mediador.MisCentros = [];
        await VuelveLaConexionAsync(cut);

        suelta.SetResult();
        await pulsacion;

        cut.FindAll("[data-pieza=presentes-resultado]").Should().BeEmpty();
        cut.FindAll("[data-pieza=presentes-no-asignado]").Should().ContainSingle();
    }

    [Fact]
    public async Task Tras_una_respuesta_perdida_se_dice_que_entrada_comprobar_no_solo_el_nombre()
    {
        var otraLucia = Lucia(HoyALasOcho.AddHours(1)) with { EmpresaContratista = "Neteges Àrea S.L.", EntradaParaSalidaManualId = EntradaPau };
        _mediador.Presentes = _ => Lista(Lucia(), otraLucia);
        _mediador.Salida = () => throw new HttpRequestException("respuesta perdida");
        var cut = await AbrirAsync();
        await cut.FindAll("[data-accion=elegir-persona]")[1].ClickAsync(new());

        await cut.Find("[data-accion=registrar-salida-sin-carne]").ClickAsync(new());

        cut.WaitForElement("[data-resultado=SinConfirmar]", Plazo).TextContent.Should()
            .Contain("Si ya no aparece esta entrada")
            .And.Contain("Lucía Ferrer Gil · Neteges Àrea S.L. · Entró hoy, a las 09:00");
    }

    [Fact]
    public async Task Al_cambiar_de_Centro_la_respuesta_tardia_del_anterior_no_pinta_sus_nombres()
    {
        var suelta = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _mediador.Retener = (r => r is ObtenerPresentesAhoraEnPorteriaQuery q && q.CentroId == CentroId, suelta);
        _mediador.Presentes = id => id == CentroId ? Lista(Lucia()) : new(OtroCentroId, "Otra planta", 1, [], [Pau()]);
        var cut = Render<PresentesEnPorteria>(p => p.Add(c => c.CentroId, CentroId));

        cut.Render(p => p.Add(c => c.CentroId, OtroCentroId));
        cut.WaitForAssertion(() => Nombres(cut).Should().Equal("Pau Serra Vidal"), Plazo);
        suelta.SetResult();
        await Task.Delay(50);
        await cut.InvokeAsync(() => { });

        Nombres(cut).Should().Equal("Pau Serra Vidal");
        cut.Markup.Should().NotContain("Lucía").And.NotContain("Planta Zaragoza Norte");
    }

    [Fact]
    public async Task La_confirmacion_y_su_resultado_reciben_el_foco()
    {
        var cut = await ElegirAsync(await AbrirAsync());
        JSInterop.VerifyFocusAsyncInvoke(1);

        await cut.Find("[data-accion=registrar-salida-sin-carne]").ClickAsync(new());

        cut.WaitForElement("[data-pieza=presentes-resultado]", Plazo);
        JSInterop.VerifyFocusAsyncInvoke(2);
    }

    private BunitJSModuleInterop ConReloj(bool visible = true)
    {
        Services.AddSingleton<TimeProvider>(_reloj);
        var visibilidad = JSInterop.SetupModule("./js/visibilidad-pagina.js");
        visibilidad.Setup<bool>("puedeRefrescarListado", _ => true).SetResult(visible);
        return visibilidad;
    }

    private void PasaUnMinuto() => _reloj.Avanzar(TimeSpan.FromMinutes(1));

    private static Task<bool> VuelveLaConexionAsync(IRenderedComponent<PresentesEnPorteria> cut) =>
        cut.InvokeAsync(() => cut.Instance.AlVolverLaConexionAsync());

    private static string[] NombresDeLaCopia(IRenderedComponent<PresentesEnPorteria> cut) =>
        cut.FindAll("[data-pieza=presentes-copia] [data-copia=nombre]").Select(n => n.TextContent).ToArray();

    [Fact]
    public async Task La_lista_abierta_se_actualiza_sola_cada_minuto_sin_perder_lo_buscado()
    {
        ConReloj();
        var cut = await AbrirAsync();
        cut.Find("[data-pieza=presentes-actualizada]").TextContent.Should().Be("Actualizado a las 14:00");
        cut.Find("input[type=search]").Input("serra");
        cut.WaitForAssertion(() => Nombres(cut).Should().Equal("Pau Serra Vidal"), Plazo);
        _mediador.Presentes = _ => Lista(Lucia(), Pau(), Pau() with { Trabajador = "Marta Serra Pons", EntradaParaSalidaManualId = Guid.NewGuid() });

        PasaUnMinuto();

        cut.WaitForAssertion(() => Nombres(cut).Should().Equal("Pau Serra Vidal", "Marta Serra Pons"), Plazo);
        // CampoTexto no devuelve al navegador lo que se teclea: si el atributo cambiara, la página habría vuelto a imponer un valor.
        cut.FindComponent<BuscadorLista>().Instance.Valor.Should().Be("serra");
        cut.Find("input[type=search]").GetAttribute("value").Should().BeEmpty();
        cut.Find("[data-pieza=presentes-actualizada]").TextContent.Should().Be("Actualizado a las 14:01");
        cut.Find(".cabecera-listado-contador").TextContent.Should().Be("3");
    }

    [Fact]
    public async Task La_actualizacion_de_cada_minuto_no_cierra_una_confirmacion_abierta()
    {
        ConReloj();
        var cut = await ElegirAsync(await AbrirAsync());

        PasaUnMinuto();

        cut.WaitForAssertion(() => Enviadas<ObtenerPresentesAhoraEnPorteriaQuery>().Should().HaveCount(2), Plazo);
        cut.Find("[data-pieza=presentes-confirmar] [data-dato=nombre]").TextContent.Should().Be("Lucía Ferrer Gil");
        await cut.Find("[data-accion=registrar-salida-sin-carne]").ClickAsync(new());
        cut.WaitForElement("[data-pieza=presentes-resultado]", Plazo);
        Enviadas<RegistrarSalidaManualCommand>().Should().Equal(new RegistrarSalidaManualCommand(CentroId, EntradaLucia));
    }

    [Fact]
    public async Task Con_la_pagina_oculta_no_se_actualiza_sola()
    {
        var visibilidad = ConReloj(visible: false);
        var cut = await AbrirAsync();

        PasaUnMinuto();

        cut.WaitForAssertion(() => visibilidad.Invocations["puedeRefrescarListado"].Should().ContainSingle(), Plazo);
        await cut.InvokeAsync(() => { });
        Enviadas<ObtenerPresentesAhoraEnPorteriaQuery>().Should().ContainSingle();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Una_actualizacion_fallida_no_pisa_la_lista_buena_ni_le_cambia_la_hora(bool sola)
    {
        ConReloj();
        var cut = await AbrirAsync();
        _mediador.Presentes = _ => throw new HttpRequestException("corte de red simulado");

        if (sola)
            PasaUnMinuto();
        else
            await cut.Find("[data-accion=actualizar-lista]").ClickAsync(new());

        cut.WaitForAssertion(() => cut.Find("[data-pieza=presentes-aviso]").TextContent
            .Should().Contain("No se ha podido actualizar la lista."), Plazo);
        Nombres(cut).Should().HaveCount(2);
        cut.Find("h1").TextContent.Should().Be("Lista del 04/10/2026 a las 14:00");

        _mediador.Presentes = _ => Lista(Pau());
        await cut.Find("[data-accion=actualizar-lista]").ClickAsync(new());
        cut.WaitForAssertion(() => Nombres(cut).Should().Equal("Pau Serra Vidal"), Plazo);
        cut.Find("[data-pieza=presentes-aviso]").TextContent.Trim().Should().BeEmpty();
        cut.Find("h1").TextContent.Should().Contain("Dentro ahora");
    }

    [Theory]
    [InlineData("es-ES", true, "En esa lista no constaba nadie dentro", "No hay nadie dentro")]
    [InlineData("es-ES", false, "No hubo coincidencias en esa lista", "no hay ninguna entrada que cerrar")]
    [InlineData("ca-ES", true, "En aquella llista no constava ningú a dins", "No hi ha ningú a dins")]
    [InlineData("ca-ES", false, "No hi va haver coincidències en aquella llista", "No consta a dins")]
    public Task Tras_recuperar_la_conexion_una_consulta_fallida_muestra_el_resultado_de_la_ultima_lectura(
        string cultura, bool vacia, string resultado, string actual) => EnCulturaAsync(cultura, async () =>
    {
        ConReloj();
        _mediador.Presentes = _ => vacia ? Lista() : Lista(Pau());
        var cut = await AbrirAsync();
        (await VuelveLaConexionAsync(cut)).Should().BeTrue();
        _mediador.Presentes = _ => throw new HttpRequestException();
        await cut.Find("[data-accion=actualizar-lista]").ClickAsync(new());
        if (!vacia)
            cut.Find("input[type=search]").Input("lucia");

        cut.WaitForAssertion(() => cut.Find("[data-zona=con-conexion]").TextContent
            .Should().Contain(resultado).And.NotContain(actual), Plazo);
        cut.Find("h1").TextContent.Should().Contain("04/10/2026").And.Contain("14:00");
        cut.Find("[data-pieza=presentes-aviso]").TextContent.Trim().Should().NotBeEmpty();
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Si_el_servidor_deja_de_dar_la_lista_no_queda_ningun_nombre_ni_en_la_copia(bool fallaMisCentros)
    {
        ConReloj();
        var cut = await ElegirAsync(await AbrirAsync());
        _mediador.Presentes = _ => SinCentro();
        // Null: la segunda respuesta, la que dice por qué, se pierde. Los nombres ya no pueden seguir.
        _mediador.MisCentros = fallaMisCentros ? null! : [];

        PasaUnMinuto();

        cut.WaitForElement(fallaMisCentros ? "[data-pieza=presentes-error]" : "[data-pieza=presentes-no-asignado]", Plazo);
        cut.Markup.Should().NotContain("Lucía").And.NotContain("Pau Serra").And.NotContain("Planta Zaragoza Norte")
            .And.NotContain("No hay nadie dentro").And.Contain("La lista no se ha cargado");
    }

    [Fact]
    public async Task La_pagina_le_pasa_al_navegador_su_raiz_para_cambiar_de_zona_si_se_cae_la_conexion()
    {
        var cut = await AbrirAsync();

        cut.WaitForAssertion(() => _moduloConexion.Invocations["vigilar"].Should().ContainSingle(), Plazo);
        _moduloConexion.Invocations["vigilar"].Single().Arguments.Should().HaveCount(2);
        cut.Find("[data-zona=con-conexion]").HasAttribute("hidden").Should().BeFalse();
        cut.Find("[data-zona=sin-conexion]").HasAttribute("hidden").Should().BeTrue("la copia solo la enseña el navegador");
    }

    [Theory]
    [InlineData("es-ES", "Dentro a las 14:00 · 2|Dentro ayer a las 14:00 · 2|Dentro el 04/10/2026 a las 14:00 · 2",
        "Lista de hoy, 14:00. Faltan las entradas y salidas posteriores.|Lista de ayer, 14:00. Faltan las entradas y salidas posteriores.|Lista del 04/10/2026, 14:00. Faltan las entradas y salidas posteriores.",
        "Sin conexión.", "No recargues ni cierres esta página: perderías la lista hasta que vuelva la conexión.",
        "Solo para consultar. Hasta que vuelva la conexión no se pueden registrar entradas ni salidas.")]
    [InlineData("ca-ES", "A dins a les 14:00 · 2|A dins ahir a les 14:00 · 2|A dins el 04/10/2026 a les 14:00 · 2",
        "Llista d'avui, 14:00. Falten les entrades i sortides posteriors.|Llista d'ahir, 14:00. Falten les entrades i sortides posteriors.|Llista del 04/10/2026, 14:00. Falten les entrades i sortides posteriors.",
        "Sense connexió.", "No tornis a carregar ni tanquis aquesta pàgina: perdries la llista fins que torni la connexió.",
        "Només per consultar. Fins que torni la connexió no es poden registrar entrades ni sortides.")]
    public Task La_copia_lleva_la_lista_entera_con_su_hora_y_ninguna_accion(
        string cultura, string titulos, string horas, string aviso, string noRecargar, string ayuda) => EnCulturaAsync(cultura, async () =>
    {
        ConReloj();
        var cut = await AbrirAsync();
        cut.Find("input[type=search]").Input("serra");
        cut.WaitForAssertion(() => Nombres(cut).Should().Equal("Pau Serra Vidal"), Plazo);

        var copia = cut.Find("[data-zona=sin-conexion]");
        NombresDeLaCopia(cut).Should().Equal(new[] { "Lucía Ferrer Gil", "Pau Serra Vidal" }, "sin buscador, la copia va sin el filtro que hubiera");
        // Van las tres formas y el navegador enseña la del día: el servidor no puede cambiar «hoy» por «ayer» sin conexión.
        copia.QuerySelectorAll("h1").Select(h => h.TextContent).Should().Equal(titulos.Split('|'));
        copia.QuerySelectorAll("[data-titulo]").Select(d => (d.GetAttribute("data-dia"), d.GetAttribute("data-fecha")))
            .Should().Equal(("hoy", "2026-10-04"), ("ayer", "2026-10-04"), ("otro", "2026-10-04"));
        copia.QuerySelectorAll("[data-pieza=presentes-hora-copia] [data-dia]").Select(d => d.TextContent).Should().Equal(horas.Split('|'));
        copia.QuerySelector("[data-cuando=perdida]")!.TextContent.Should().Be(aviso);
        copia.QuerySelector("[data-pieza=presentes-no-recargar][data-cuando=perdida]")!.TextContent.Should().Be(noRecargar);
        copia.QuerySelector(".presentes-ayuda")!.TextContent.Should().Be(ayuda);
        var hoy = DiaDeNegocio.Hoy();
        var entrada = copia.QuerySelector("[data-copia=entrada]")!;
        entrada.QuerySelectorAll("[data-dia]").Should().HaveCount(3)
            .And.OnlyContain(d => d.GetAttribute("data-fecha") == hoy.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
        entrada.QuerySelector("[data-dia=otro]")!.TextContent.Should().Contain(hoy.ToString("dd/MM/yyyy", CultureInfo.InvariantCulture));
        copia.QuerySelectorAll("button, a, input").Select(b => b.GetAttribute("data-accion")).Should().Equal("recargar-lista");
        cut.Markup.Should().NotContain(EntradaLucia.ToString());
    });

    [Fact]
    public async Task La_copia_de_un_Centro_vacio_dice_que_era_a_esa_hora_y_sin_lista_no_dice_que_no_haya_nadie()
    {
        _mediador.Presentes = _ => throw new HttpRequestException("corte de red simulado");
        var cut = await AbrirAsync();
        cut.Find("[data-zona=sin-conexion]").TextContent.Should().Contain("La lista no se ha cargado").And.Contain("Puede haber personas dentro.")
            .And.NotContain("nadie").And.NotContain("No recargues", "no hay ninguna lista que perder");

        _mediador.Presentes = _ => Lista();
        await cut.Find("[data-accion=actualizar-lista]").ClickAsync(new());

        cut.WaitForAssertion(() => cut.Find("[data-zona=sin-conexion]").TextContent
            .Should().Contain("A esa hora no constaba nadie dentro.").And.NotContain("No hay nadie dentro"), Plazo);
    }

    [Fact]
    public async Task Al_volver_la_conexion_la_lista_se_lee_otra_vez_y_se_dice()
    {
        ConReloj();
        var cut = await AbrirAsync();
        _mediador.Presentes = _ => Lista(Pau());

        (await VuelveLaConexionAsync(cut)).Should().BeTrue();

        Nombres(cut).Should().Equal("Pau Serra Vidal");
        cut.Find("[data-pieza=presentes-aviso]").TextContent.Should().Contain("Conexión recuperada. Lista actualizada a las 14:00");
        cut.FindAll("[data-pieza=presentes-actualizada]").Should().BeEmpty("la hora ya va en el aviso");
        PasaUnMinuto();
        cut.WaitForAssertion(() => cut.Find("[data-pieza=presentes-aviso]").TextContent.Trim().Should().BeEmpty(), Plazo);
    }

    [Fact]
    public async Task Al_volver_la_conexion_sin_poder_leer_la_lista_no_se_da_por_actualizada()
    {
        var cut = await AbrirAsync();
        _mediador.Presentes = _ => throw new HttpRequestException("corte de red simulado");

        (await VuelveLaConexionAsync(cut)).Should().BeFalse("el navegador tiene que seguir enseñando la copia, sin acciones");

        NombresDeLaCopia(cut).Should().HaveCount(2);
        cut.Markup.Should().NotContain("Conexión recuperada.");
    }

    [Fact]
    public async Task Si_la_persona_salio_durante_el_corte_su_confirmacion_ya_no_se_ofrece()
    {
        var cut = await ElegirAsync(await AbrirAsync());
        cut.Find("[data-pieza=presentes-salida-pendiente]").TextContent.Should().Contain("No se ha podido confirmar la salida de Lucía Ferrer Gil.");
        _mediador.Presentes = _ => Lista(Pau());

        (await VuelveLaConexionAsync(cut)).Should().BeTrue();

        cut.Find("[data-pieza=presentes-resultado]").GetAttribute("data-resultado").Should().Be("YaNoConsta");
        cut.FindAll("[data-accion=registrar-salida-sin-carne]").Should().BeEmpty();
    }

    [Fact]
    public async Task Quien_acaba_de_salir_no_queda_en_la_copia_aunque_llegue_una_lectura_anterior()
    {
        ConReloj();
        var cut = await ElegirAsync(await AbrirAsync());
        var suelta = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _mediador.Retener = (r => r is ObtenerPresentesAhoraEnPorteriaQuery, suelta);
        var anterior = VuelveLaConexionAsync(cut);

        await cut.Find("[data-accion=registrar-salida-sin-carne]").ClickAsync(new());
        cut.WaitForElement("[data-pieza=presentes-resultado]", Plazo);
        suelta.SetResult();

        (await anterior).Should().BeFalse();
        NombresDeLaCopia(cut).Should().Equal("Pau Serra Vidal");
        cut.Find("[data-zona=sin-conexion] h1").TextContent.Should().Be("Lista del 04/10/2026 a las 14:00, tras la salida · 1");
        cut.Find("[data-pieza=presentes-hora-copia]").TextContent.Should().Contain("total inicial de 2");
        cut.FindAll("[data-pieza=presentes-salida-pendiente]").Should().BeEmpty("esta salida sí consta");
    }

    [Theory]
    [InlineData("es-ES", "Lista del 04/10/2026 a las 14:00, tras la salida · 0", "Tras descontar la salida, la lista quedó vacía.", "A esa hora no constaba nadie dentro.")]
    [InlineData("ca-ES", "Llista del 04/10/2026 a les 14:00, després de la sortida · 0", "Després de descomptar la sortida, la llista va quedar buida.", "A aquella hora no constava ningú a dins.")]
    public Task La_copia_distingue_la_ultima_lectura_de_la_salida_que_dejo_la_lista_vacia(
        string cultura, string titulo, string vacia, string vaciaAlLeer) => EnCulturaAsync(cultura, async () =>
    {
        ConReloj();
        _mediador.Presentes = _ => Lista(Lucia());
        var cut = await ElegirAsync(await AbrirAsync());
        _mediador.Salida = () => Result.Exito(new RegistroAccesoDto(Guid.NewGuid(), TipoRegistroAcceso.Salida,
            VeredictoRegistroAcceso.NoAutorizado, _reloj.GetUtcNow().UtcDateTime.AddMinutes(5), false));
        await cut.Find("[data-accion=registrar-salida-sin-carne]").ClickAsync(new());

        cut.WaitForAssertion(() => cut.Find("[data-zona=sin-conexion] h1").TextContent.Should().Be(titulo), Plazo);
        cut.Find("[data-pieza=presentes-hora-copia]").TextContent.Should().Contain("14:00").And.Contain("total inicial de 1").And.Contain("14:05");
        cut.Find("[data-zona=sin-conexion]").TextContent.Should().Contain(vacia).And.NotContain(vaciaAlLeer);
        NombresDeLaCopia(cut).Should().BeEmpty();

        _mediador.Presentes = _ => throw new HttpRequestException();
        await cut.Find("[data-accion=volver-a-la-lista]").ClickAsync(new());
        cut.WaitForElement("[data-pieza=presentes-error]", Plazo);
        cut.Find("[data-zona=sin-conexion] h1").TextContent.Should().Be(titulo);
        cut.Find("[data-pieza=presentes-hora-copia]").TextContent.Should().Contain("14:00").And.Contain("14:05");

        _mediador.Presentes = _ => Lista();
        await cut.Find("[data-accion=actualizar-lista]").ClickAsync(new());
        cut.WaitForAssertion(() => cut.Find("[data-zona=sin-conexion]").TextContent.Should().Contain(vaciaAlLeer).And.NotContain(vacia), Plazo);
    });
}
