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
/// aquí se prueba lo que la página hace con cada respuesta. En particular, que nunca afirma que no hay nadie dentro: sin entradas abiertas dice que no constan.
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
        public int FallosAlImportarLaVigilancia { get; set; }
        /// <summary>Se completa cuando la transferencia ya está apuntada y retenida: no repinta, así que se espera aquí.</summary>
        public TaskCompletionSource EnEspera { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, object?[]? args) =>
            InvokeAsync<TValue>(identifier, CancellationToken.None, args);

        public async ValueTask<TValue> InvokeAsync<TValue>(string identifier, CancellationToken cancellationToken, object?[]? args)
        {
            Preparadas.Add((identifier, args!));
            if (Retener is { } retenida)
            {
                EnEspera.TrySetResult();
                await retenida.Task;
            }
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

        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, CancellationToken cancellationToken, object?[]? args)
        {
            if (identifier == "import" && args is ["./js/lista-sin-conexion.js"] && modulo.FallosAlImportarLaVigilancia > 0)
            {
                modulo.FallosAlImportarLaVigilancia--;
                return ValueTask.FromException<TValue>(new JSException("fallo simulado"));
            }
            return identifier == "import" && args is [Modulo]
                ? ValueTask.FromResult((TValue)(object)modulo)
                : resto.InvokeAsync<TValue>(identifier, cancellationToken, args);
        }
    }

    private sealed class MediadorDePrueba : IMediator
    {
        public List<object> Peticiones { get; } = [];
        public CaeManager.Application.Common.PuertaAccesoDatos? Puerta { get; set; }
        public CancellationToken TokenRetenido { get; private set; }
        public Func<Guid, PresentesAhoraDto> Presentes { get; set; } = _ => Lista(Lucia(), Pau());
        public IReadOnlyList<CentroDeControlAccesoDto> MisCentros { get; set; } = [new(CentroId, "Planta Zaragoza Norte")];
        public Func<Result<RegistroAccesoDto>> Salida { get; set; } = () => Result.Exito(
            new RegistroAccesoDto(Guid.NewGuid(), TipoRegistroAcceso.Salida, VeredictoRegistroAcceso.NoAutorizado, SalioEnUtc, false));
        public Func<ListaEvacuacionDto?> Evacuacion { get; set; } = () => new(SalioEnUtc, 2, "Lucía\r\n"u8.ToArray());

        /// <summary>Si se fija, la primera petición que cumpla el predicado espera a que el test la suelte.</summary>
        public (Func<object, bool> Cual, TaskCompletionSource Suelta)? Retener { get; set; }
        /// <summary>Se completa cuando la petición retenida ya está apuntada: no repinta, así que se espera aquí.</summary>
        public TaskCompletionSource EnEspera { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<TResponse> Send<TResponse>(IRequest<TResponse> request, CancellationToken cancellationToken = default) =>
            Puerta is null ? ResponderAsync(request, cancellationToken)
                : Puerta.EjecutarAsync(() => ResponderAsync(request, cancellationToken), cancellationToken);

        private async Task<TResponse> ResponderAsync<TResponse>(IRequest<TResponse> request, CancellationToken cancellationToken)
        {
            await Task.Yield();
            lock (Peticiones)
                Peticiones.Add(request);
            if (Retener is { } retenida && retenida.Cual(request))
            {
                Retener = null;
                TokenRetenido = cancellationToken;
                EnEspera.TrySetResult();
                if (Puerta is null) await retenida.Suelta.Task;
                else await retenida.Suelta.Task.WaitAsync(cancellationToken);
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
    private static readonly DateTime HoyALasOcho = DiaDeNegocio.EnUtc(DiaDeNegocio.Hoy(), new TimeOnly(8, 0));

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

    private void ComprobarFocoEnLista(IRenderedComponent<PresentesEnPorteria> cut, int llamadas)
    {
        // Al repintar el mismo nodo, bUnit deja vacío el atributo de captura. Blazor conserva el Id en @ref.
        var lista = cut.Find("[data-zona=con-conexion]");
        lista.HasAttribute("blazor:elementreference").Should().BeTrue();
        lista.GetAttribute("tabindex").Should().Be("-1");
        lista.GetAttribute("aria-label").Should().Be("Dentro ahora");
        var contenido = (ElementReference)typeof(PresentesEnPorteria)
            .GetField("_contenido", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(cut.Instance)!;
        contenido.Id.Should().NotBeNullOrEmpty();
        var destino = (ElementReference)JSInterop.VerifyFocusAsyncInvoke(llamadas)[llamadas - 1].Arguments[0]!;
        destino.Id.Should().Be(contenido.Id);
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
        boton.GetAttribute("aria-label").Should().Be("Registrar salida de Lucía Ferrer Gil · Montajes Moncayo S.L. · Entró hoy, a las 08:00");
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
        _mediador.Presentes = _ => Lista(Lucia(DiaDeNegocio.EnUtc(dia, new TimeOnly(8, 0))));

        var cut = await AbrirAsync();

        var hora = string.Format(CultureInfo.InvariantCulture, esperado, dia.ToString("dd/MM/yyyy", CultureInfo.InvariantCulture));
        cut.Find("[data-dato=entrada]").TextContent.Should().Be(hora);
        var accion = cultura == "ca-ES" ? "Registrar la sortida de" : "Registrar salida de";
        var boton = cut.Find("[data-accion=elegir-persona]");
        boton.GetAttribute("aria-label").Should().StartWith(boton.TextContent.Trim());
        boton.GetAttribute("aria-label").Should()
            .Be($"{accion} Lucía Ferrer Gil · Montajes Moncayo S.L. · {hora}");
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
        cut.Markup.Should().NotContain("No consta ninguna entrada abierta");
        cut.FindAll("[data-accion=descargar-evacuacion]").Should().ContainSingle("la lista de evacuación es la del Centro entero");
        cut.Find("[data-pieza=presentes-alcance]").TextContent.Should().Contain("Solo incluye a quien tiene una entrada registrada.");
    }

    [Fact]
    public async Task Rectificar_exige_confirmar_la_entrada_exacta_y_no_anuncia_una_salida()
    {
        _mediador.Salida = () => Result.Exito(new RegistroAccesoDto(Guid.NewGuid(), TipoRegistroAcceso.Rectificacion,
            VeredictoRegistroAcceso.NoAutorizado, SalioEnUtc, false));
        var cut = await ElegirAsync(await AbrirAsync());
        var confirmarSalida = cut.FindComponents<Boton>()
            .Single(b => b.Instance.AtributosAdicionales?.GetValueOrDefault("data-accion") is "registrar-salida-sin-carne")
            .Instance.OnClick;
        await cut.Find("[data-accion=rectificar-entrada]").ClickAsync(new());
        await cut.InvokeAsync(() => confirmarSalida.InvokeAsync());
        Enviadas<RegistrarSalidaManualCommand>().Should().BeEmpty();
        cut.FindAll("[data-accion=registrar-salida-sin-carne]").Should().BeEmpty();
        cut.FindAll(".boton-primario").Select(b => b.GetAttribute("data-accion")).Should().Equal("confirmar-rectificacion");
        await cut.Find("[data-accion=confirmar-rectificacion]").ClickAsync(new());
        Enviadas<RegistrarSalidaManualCommand>().Should().Equal(
            new RegistrarSalidaManualCommand(CentroId, EntradaLucia) { RectificarEntradaErronea = true });
        cut.WaitForAssertion(() => cut.Find("[data-pieza=presentes-resultado]").TextContent
            .Should().Contain("Entrada rectificada").And.NotContain("Salida registrada"), Plazo);
        cut.Find("h1").TextContent.Should().NotContain("Salida");
        NombresDeLaCopia(cut).Should().Equal("Lucía Ferrer Gil", "Pau Serra Vidal");
        cut.Find("[data-pieza=copia-antes-de-rectificar]").TextContent.Should().Contain("entrada anterior");
        _mediador.Presentes = _ => Lista(Pau());
        await cut.Find("[data-accion=volver-a-la-lista]").ClickAsync(new());
        NombresDeLaCopia(cut).Should().Equal("Pau Serra Vidal");
        cut.FindAll("[data-pieza=copia-antes-de-rectificar]").Should().BeEmpty();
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

        cut.FindAll(".boton-primario").Select(b => b.GetAttribute("data-accion")).Should().Equal("registrar-salida-sin-carne");
        await cut.Find("[data-accion=registrar-salida-sin-carne]").ClickAsync(new());

        cut.WaitForAssertion(() => cut.Find("[data-pieza=presentes-resultado]").TextContent
            .Should().Contain("Salida registrada").And.Contain("Lucía Ferrer Gil · 15:30"), Plazo);
        Enviadas<RegistrarSalidaManualCommand>().Should().Equal(new RegistrarSalidaManualCommand(CentroId, EntradaLucia));

        // Al volver, la lista se pide otra vez: la persona ya no está en ella.
        _mediador.Presentes = _ => Lista(Pau());
        cut.FindAll(".boton-primario").Select(b => b.GetAttribute("data-accion")).Should().Equal("volver-a-la-lista");
        await cut.Find("[data-accion=volver-a-la-lista]").ClickAsync(new());
        cut.WaitForAssertion(() => Nombres(cut).Should().Equal("Pau Serra Vidal"), Plazo);
        cut.FindAll(".boton-primario").Should().BeEmpty();
        Enviadas<ObtenerPresentesAhoraEnPorteriaQuery>().Should().HaveCount(2);
    }

    [Fact]
    public async Task Volver_sin_confirmar_no_registra_nada()
    {
        var cut = await ElegirAsync(await AbrirAsync());

        await cut.Find("[data-accion=volver-sin-registrar]").ClickAsync(new());

        cut.WaitForAssertion(() => Nombres(cut).Should().HaveCount(2), Plazo);
        ComprobarFocoEnLista(cut, 2);
        Enviadas<RegistrarSalidaManualCommand>().Should().BeEmpty();
    }

    [Fact]
    public async Task Un_segundo_toque_de_la_lista_en_transito_no_cambia_a_quien_se_confirma()
    {
        var cut = await AbrirAsync();
        var tocarPau = cut.FindComponents<Boton>()
            .Where(b => b.Instance.AtributosAdicionales?.GetValueOrDefault("data-accion") is "elegir-persona")
            .Select(b => b.Instance.OnClick).ElementAt(1);

        await ElegirAsync(cut);
        await cut.InvokeAsync(() => tocarPau.InvokeAsync());

        cut.Find("[data-pieza=presentes-confirmar] [data-dato=nombre]").TextContent.Should().Be("Lucía Ferrer Gil");
        await cut.Find("[data-accion=registrar-salida-sin-carne]").ClickAsync(new());
        Enviadas<RegistrarSalidaManualCommand>().Should().Equal(new RegistrarSalidaManualCommand(CentroId, EntradaLucia));
    }

    [Fact]
    public async Task Una_confirmacion_de_Lucia_que_llega_con_Pau_ya_elegido_no_registra_su_salida()
    {
        var cut = await ElegirAsync(await AbrirAsync());
        var confirmarLucia = cut.FindComponents<Boton>()
            .Single(b => b.Instance.AtributosAdicionales?.GetValueOrDefault("data-accion") is "registrar-salida-sin-carne")
            .Instance.OnClick;
        await cut.Find("[data-accion=volver-sin-registrar]").ClickAsync(new());
        await cut.FindAll("[data-accion=elegir-persona]")[1].ClickAsync(new());

        await cut.InvokeAsync(() => confirmarLucia.InvokeAsync());
        Enviadas<RegistrarSalidaManualCommand>().Should().BeEmpty();

        await cut.Find("[data-accion=registrar-salida-sin-carne]").ClickAsync(new());
        Enviadas<RegistrarSalidaManualCommand>().Should().Equal(new RegistrarSalidaManualCommand(CentroId, EntradaPau));
    }

    [Fact]
    public async Task Entre_dos_homonimas_la_confirmacion_anterior_no_cierra_la_segunda_estancia()
    {
        var primera = Lucia();
        var segunda = primera with { EntradaParaSalidaManualId = EntradaPau };
        _mediador.Presentes = _ => Lista(primera, segunda);
        var cut = await ElegirAsync(await AbrirAsync());
        var confirmarPrimera = cut.FindComponents<Boton>()
            .Single(b => b.Instance.AtributosAdicionales?.GetValueOrDefault("data-accion") is "registrar-salida-sin-carne")
            .Instance.OnClick;

        await cut.Find("[data-accion=volver-sin-registrar]").ClickAsync(new());
        await cut.FindAll("[data-accion=elegir-persona]")[1].ClickAsync(new());
        cut.FindAll(AvisoDeEntradasIguales).Should().ContainSingle();
        await cut.InvokeAsync(() => confirmarPrimera.InvokeAsync());
        Enviadas<RegistrarSalidaManualCommand>().Should().BeEmpty();

        await cut.Find("[data-accion=registrar-salida-sin-carne]").ClickAsync(new());
        Enviadas<RegistrarSalidaManualCommand>().Should().Equal(new RegistrarSalidaManualCommand(CentroId, EntradaPau));
    }

    [Fact]
    public async Task Un_doble_toque_en_confirmar_registra_una_sola_salida()
    {
        var suelta = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _mediador.Retener = (r => r is RegistrarSalidaManualCommand, suelta);
        var cut = await ElegirAsync(await AbrirAsync());
        var manejador = typeof(PresentesEnPorteria).GetMethod("RegistrarSalidaAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;
        Task Tocar() => cut.InvokeAsync(() => (Task)manejador.Invoke(cut.Instance, [false])!);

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
        var aviso = cut.Find("[data-resultado=YaNoConsta][role=group]");
        JSInterop.VerifyFocusAsyncInvoke(2)[1].Arguments[0].ShouldBeElementReferenceTo(aviso);
        cut.Find($"#{aviso.GetAttribute("aria-labelledby")}").TextContent.Should().Be("La entrada seleccionada ya no está abierta");
        cut.Find($"#{aviso.GetAttribute("aria-describedby")}").TextContent.Should().Contain("Lucía Ferrer Gil");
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
            .Should().Contain("No se ha podido confirmar la salida").And.Contain("Que ya no aparezca no confirma la salida de esta entrada: Lucía Ferrer Gil · Montajes Moncayo S.L.")
            .And.NotContain("está registrada"), Plazo);
        cut.FindAll("[data-accion=registrar-salida-sin-carne]").Should().BeEmpty("no se ofrece repetir sin mirar antes la lista");
        cut.FindAll(".boton-primario").Select(b => b.GetAttribute("data-accion")).Should().Equal("volver-a-la-lista");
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
        // A un Centro cerrado solo se llega con entradas abiertas, y se dice.
        // La pantalla no vuelve a consultar un Centro cerrado: dice lo que había al consultarlo, no lo que hay ahora.
        cut.Markup.Contains("Cuando se consultó, constaban entradas abiertas").Should().Be(caso == "cerrado");
        cut.Markup.Should().NotContain("Constan entradas abiertas");
        cut.Markup.Should().NotContain("No consta ninguna entrada abierta");
        cut.FindAll(".cabecera-listado-contador, [data-accion=descargar-evacuacion], [data-accion=elegir-persona]").Should().BeEmpty();
    }

    [Fact]
    public async Task Un_fallo_al_cargar_no_ensena_un_cero_y_deja_volver_a_intentarlo()
    {
        _mediador.Presentes = _ => throw new HttpRequestException("corte de red simulado");
        var cut = await AbrirAsync();

        cut.Find("[data-pieza=presentes-error]").TextContent.Should().Contain("No se ha podido comprobar");
        cut.FindAll(".cabecera-listado-contador").Should().BeEmpty();
        cut.Markup.Should().NotContain("No consta ninguna entrada abierta");

        _mediador.Presentes = _ => Lista(Lucia());
        await cut.Find("[data-accion=actualizar-lista]").ClickAsync(new());
        cut.WaitForAssertion(() => Nombres(cut).Should().Equal("Lucía Ferrer Gil"), Plazo);
    }

    [Theory]
    [InlineData("es-ES", "No consta ninguna entrada abierta", "el sistema no lo sabe")]
    [InlineData("ca-ES", "No consta cap entrada oberta", "el sistema no ho sap")]
    public Task Sin_entradas_abiertas_no_ensena_un_cero_y_avisa_de_que_puede_haber_gente(string cultura, string titulo, string aviso) => EnCulturaAsync(cultura, async () =>
    {
        _mediador.Presentes = _ => Lista();

        var cut = await AbrirAsync();

        cut.Find("[data-pieza=presentes-vacio] h3").TextContent.Should().Be(titulo);
        cut.Find("[data-pieza=presentes-vacio]").TextContent.Should().Contain(aviso);
        cut.FindAll(".cabecera-listado-contador").Should().BeEmpty();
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
        if (excepcion)
        {
            Nombres(cut).Should().HaveCount(2, "un corte de red no retira la lista");
            NombresDeLaCopia(cut).Should().HaveCount(2);
        }
        else
        {
            Nombres(cut).Should().BeEmpty("la consulta puede haber denegado la descarga");
            NombresDeLaCopia(cut).Should().BeEmpty();
        }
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
        await _modulo.EnEspera.Task.WaitAsync(Plazo);
        _modulo.Preparadas.Should().ContainSingle();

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

        var aviso = cut.WaitForElement("[data-resultado=SinConfirmar][role=group]", Plazo);
        aviso.GetAttribute("aria-label").Should().StartWith("No se ha podido confirmar la salida").And.Contain("Lucía Ferrer Gil");
        JSInterop.VerifyFocusAsyncInvoke(2)[1].Arguments[0].ShouldBeElementReferenceTo(aviso);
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
        await _mediador.EnEspera.Task.WaitAsync(Plazo);
        Enviadas<RegistrarSalidaManualCommand>().Should().ContainSingle();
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
            .Contain("Que ya no aparezca no confirma la salida de esta entrada")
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
        JSInterop.VerifyFocusAsyncInvoke().Arguments[0].ShouldBeElementReferenceTo(cut.Find("[data-pieza=presentes-confirmar]"));

        await cut.Find("[data-accion=registrar-salida-sin-carne]").ClickAsync(new());

        var resultado = cut.WaitForElement("[data-pieza=presentes-resultado][role=group]", Plazo);
        resultado.GetAttribute("aria-label").Should().StartWith("Salida registrada").And.Contain("Lucía Ferrer Gil");
        resultado.HasAttribute("aria-live").Should().BeFalse();
        JSInterop.VerifyFocusAsyncInvoke(2)[1].Arguments[0].ShouldBeElementReferenceTo(resultado);

        await cut.Find("[data-accion=volver-a-la-lista]").ClickAsync(new());
        cut.WaitForElement("[data-pieza=presentes-lista]", Plazo);
        ComprobarFocoEnLista(cut, 3);
    }

    private BunitJSModuleInterop ConReloj(bool visible = true, Action? alPreguntar = null, Exception? fallo = null)
    {
        Services.AddSingleton<TimeProvider>(_reloj);
        var visibilidad = JSInterop.SetupModule("./js/visibilidad-pagina.js");
        var consulta = visibilidad.Setup<bool>("puedeRefrescarListado", _ =>
        {
            alPreguntar?.Invoke();
            return true;
        });
        if (fallo is null)
            consulta.SetResult(visible);
        else
            consulta.SetException(fallo);
        return visibilidad;
    }

    private void PasaUnMinuto() => _reloj.Avanzar(TimeSpan.FromMinutes(1));

    private static Task<bool> VuelveLaConexionAsync(IRenderedComponent<PresentesEnPorteria> cut, bool huboCorte = true) =>
        cut.InvokeAsync(() => cut.Instance.AlVolverLaConexionAsync(huboCorte));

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
        JSInterop.Invocations.Where(i => i.Identifier.EndsWith(".focus", StringComparison.Ordinal)).Should().BeEmpty();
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

    private static PresenteAhoraDto OtraLucia(DateTime? entradaUtc = null) =>
        Lucia(entradaUtc) with { EntradaParaSalidaManualId = Guid.NewGuid() };

    private const string AvisoDeEntradasIguales = "[data-pieza=presentes-confirmar] [data-pieza=presentes-entradas-iguales]";

    [Theory]
    [InlineData("es", "Ha habido más de una entrada con este nombre, esta Empresa y esta hora. Comprueba la identidad de la persona antes de confirmar la salida.")]
    [InlineData("ca-ES", "Hi ha hagut més d'una entrada amb aquest nom, aquesta Empresa i aquesta hora. Comprova la identitat de la persona abans de confirmar la sortida.")]
    public async Task Con_dos_entradas_que_se_ven_iguales_la_confirmacion_pide_comprobar_la_identidad(string cultura, string aviso)
    {
        await EnCulturaAsync(cultura, async () =>
        {
            // Treinta segundos después: la pantalla pinta la misma hora.
            _mediador.Presentes = _ => Lista(Lucia(), OtraLucia(HoyALasOcho.AddSeconds(30)));

            var cut = await ElegirAsync(await AbrirAsync());

            var alerta = cut.Find(AvisoDeEntradasIguales);
            alerta.TextContent.Should().Be(aviso);
            alerta.GetAttribute("role").Should().Be("alert");
        });
    }

    [Fact]
    public async Task Sin_otra_entrada_con_el_mismo_nombre_Empresa_y_hora_la_confirmacion_no_avisa()
    {
        _mediador.Presentes = _ => Lista(
            Lucia(),
            Pau(),
            OtraLucia(HoyALasOcho.AddMinutes(1)),
            OtraLucia() with { EmpresaContratista = "Otra Empresa S.L." },
            OtraLucia() with { Trabajador = "Lucía Ferrer Puig" });

        var cut = await ElegirAsync(await AbrirAsync());

        cut.FindAll(AvisoDeEntradasIguales).Should().BeEmpty();
    }

    [Fact]
    public async Task El_aviso_aparece_si_la_otra_entrada_llega_con_la_confirmacion_abierta_y_no_se_retira_si_se_va()
    {
        ConReloj();
        var cut = await ElegirAsync(await AbrirAsync());
        cut.FindAll(AvisoDeEntradasIguales).Should().BeEmpty();

        _mediador.Presentes = _ => Lista(Lucia(), OtraLucia());
        PasaUnMinuto();
        cut.WaitForElement(AvisoDeEntradasIguales, Plazo);

        // Llegó con la confirmación abierta y se va sin cerrarla: el aviso sigue.
        var ida = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _mediador.Presentes = _ =>
        {
            ida.TrySetResult();
            return Lista(Lucia());
        };
        PasaUnMinuto();
        await ida.Task.WaitAsync(Plazo);
        await cut.InvokeAsync(() => { });
        cut.FindAll(AvisoDeEntradasIguales).Should().ContainSingle();

        // Elegida con las dos a la vista: que la otra salga de la lista no lo retira.
        _mediador.Presentes = _ => Lista(Lucia(), OtraLucia());
        await cut.Find("[data-accion=volver-sin-registrar]").ClickAsync(new());
        await cut.Find("[data-accion=actualizar-lista]").ClickAsync(new());
        cut.WaitForAssertion(() => Nombres(cut).Should().HaveCount(2), Plazo);
        await ElegirAsync(cut);
        var releida = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _mediador.Presentes = _ =>
        {
            releida.TrySetResult();
            return Lista(Lucia());
        };
        PasaUnMinuto();
        await releida.Task.WaitAsync(Plazo);
        // La consulta corre en el dispatcher: al pasar por él la lista nueva ya está pintada.
        await cut.InvokeAsync(() => { });
        cut.FindAll(AvisoDeEntradasIguales).Should().ContainSingle();
    }

    [Fact]
    public async Task Con_la_pagina_oculta_no_se_actualiza_sola()
    {
        // Con la página oculta no hay repintado: la señal la da la propia consulta de visibilidad.
        var preguntada = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var visibilidad = ConReloj(visible: false, () => preguntada.TrySetResult());
        var cut = await AbrirAsync();

        PasaUnMinuto();

        await preguntada.Task.WaitAsync(Plazo);
        // La consulta corre en el dispatcher: al pasar por él ya está apuntada y el ciclo ha decidido.
        await cut.InvokeAsync(() => { });
        visibilidad.Invocations["puedeRefrescarListado"].Should().ContainSingle();
        Enviadas<ObtenerPresentesAhoraEnPorteriaQuery>().Should().ContainSingle();
        cut.Find("h1").TextContent.Should().Contain("Dentro ahora", "la lista tiene un minuto");
    }

    // La consulta de visibilidad que dice que no (pestaña oculta, panel o menú abierto) y la que falla.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Una_lista_que_lleva_minutos_sin_releerse_no_se_presenta_como_la_de_ahora_y_dice_su_dia(bool fallaLaConsulta)
    {
        ConReloj(visible: false, fallo: fallaLaConsulta ? new JSException("fallo simulado") : null);
        var cut = await AbrirAsync();

        _reloj.Avanzar(TimeSpan.FromMinutes(5));

        cut.WaitForAssertion(() => cut.Find("h1").TextContent.Should().Be("Lista del 04/10/2026 a las 14:00"), Plazo);
        cut.Find("[data-pieza=presentes-aviso]").TextContent.Should().Contain("No se ha podido actualizar la lista.");
        cut.FindAll("[data-pieza=presentes-actualizada]").Should().BeEmpty();
        Enviadas<ObtenerPresentesAhoraEnPorteriaQuery>().Should().ContainSingle();
    }

    private Func<object, bool> EsLaListaDePresentes => peticion => peticion is ObtenerPresentesAhoraEnPorteriaQuery;

    private TaskCompletionSource RetenerLaSiguienteLista()
    {
        var suelta = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _mediador.Retener = (EsLaListaDePresentes, suelta);
        return suelta;
    }

    [Fact]
    public async Task Un_refresco_que_no_contesta_no_deja_la_lista_presentada_como_la_de_ahora()
    {
        ConReloj();
        var cut = await AbrirAsync();
        var suelta = RetenerLaSiguienteLista();

        PasaUnMinuto();
        await _mediador.EnEspera.Task.WaitAsync(Plazo);
        _reloj.Avanzar(TimeSpan.FromSeconds(90));

        cut.WaitForAssertion(() => cut.Find("h1").TextContent.Should().Be("Lista del 04/10/2026 a las 14:00"), Plazo);

        // Nada queda a medias al terminar: se suelta la consulta y se espera a la siguiente lectura.
        _mediador.Presentes = _ => Lista(Pau());
        suelta.SetResult();
        PasaUnMinuto();
        cut.WaitForAssertion(() => Nombres(cut).Should().Equal("Pau Serra Vidal"), Plazo);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Al_vencer_el_plazo_la_consulta_libera_la_puerta_del_circuito(bool reconexion)
    {
        ConReloj();
        var cut = await AbrirAsync();
        var puerta = new CaeManager.Application.Common.PuertaAccesoDatos();
        _mediador.Puerta = puerta;
        var suelta = RetenerLaSiguienteLista();
        try
        {
            var lectura = cut.InvokeAsync(async () =>
            {
                if (reconexion) await cut.Instance.AlVolverLaConexionAsync(true);
                else await cut.Instance.AlVolverAVerseAsync();
            });
            await _mediador.EnEspera.Task.WaitAsync(Plazo);
            _reloj.Avanzar(TimeSpan.FromMinutes(2));
            await lectura.WaitAsync(Plazo);

            _mediador.TokenRetenido.IsCancellationRequested.Should().BeTrue();
            await puerta.EjecutarAsync(() => Task.CompletedTask).WaitAsync(Plazo);
        }
        finally
        {
            suelta.TrySetResult();
        }
    }

    [Fact]
    public async Task Una_consulta_que_no_contesta_no_detiene_el_refresco_de_cada_minuto()
    {
        ConReloj();
        var cut = await AbrirAsync();
        var suelta = RetenerLaSiguienteLista();
        PasaUnMinuto();
        await _mediador.EnEspera.Task.WaitAsync(Plazo);
        _mediador.Presentes = _ => Lista(Pau());

        _reloj.Avanzar(TimeSpan.FromMinutes(3));

        cut.WaitForAssertion(() => Nombres(cut).Should().Equal("Pau Serra Vidal"), Plazo);
        suelta.SetResult();
    }

    [Fact]
    public async Task Actualizada_a_mano_una_vuelta_sin_respuesta_no_frena_el_refresco_siguiente()
    {
        ConReloj();
        var cut = await AbrirAsync();
        var suelta = RetenerLaSiguienteLista();
        var vuelta = cut.InvokeAsync(() => cut.Instance.AlVolverAVerseAsync());
        await _mediador.EnEspera.Task.WaitAsync(Plazo);
        await cut.Find("[data-accion=actualizar-lista]").ClickAsync(new());
        _mediador.Presentes = _ => Lista(Pau());

        PasaUnMinuto();

        cut.WaitForAssertion(() => Nombres(cut).Should().Equal("Pau Serra Vidal"), Plazo);
        suelta.SetResult();
        await vuelta.WaitAsync(Plazo);
    }

    [Fact]
    public async Task La_antiguedad_se_mide_en_cualquier_repintado()
    {
        ConReloj(visible: false);
        var cut = await AbrirAsync();
        _reloj.Avanzar(TimeSpan.FromSeconds(5));
        await cut.Find("[data-accion=actualizar-lista]").ClickAsync(new());
        // Pasado el plazo y antes del siguiente control de antigüedad: nada ha repintado todavía.
        _reloj.Avanzar(TimeSpan.FromSeconds(122));
        await cut.InvokeAsync(() => { });
        cut.Find("h1").TextContent.Should().Contain("Dentro ahora");

        cut.Find("input[type=search]").Input("serra");

        cut.WaitForAssertion(() => cut.Find("h1").TextContent.Should().Be("Lista del 04/10/2026 a las 14:00"), Plazo);
    }

    [Theory]
    [InlineData("es-ES", "Cuando se consultó, constaban entradas abiertas", "Constan entradas abiertas")]
    [InlineData("ca-ES", "Quan es va consultar, hi constaven entrades obertes", "Consten entrades obertes")]
    public Task El_Centro_cerrado_habla_del_momento_de_la_consulta(string cultura, string dicho, string noDicho) =>
        EnCulturaAsync(cultura, async () =>
        {
            _mediador.Presentes = _ => SinCentro();
            _mediador.MisCentros = [new(CentroId, "Planta Zaragoza Norte") { SoloSalida = true }];

            var cut = await AbrirAsync();

            cut.Find("[data-pieza=presentes-centro-cerrado]").TextContent.Should().Contain(dicho).And.NotContain(noDicho);
        });

    [Fact]
    public async Task Una_respuesta_que_llega_pasado_el_plazo_no_se_presenta_como_la_de_ahora()
    {
        ConReloj(visible: false);
        var cut = await AbrirAsync();
        var suelta = RetenerLaSiguienteLista();
        var actualizacion = cut.Find("[data-accion=actualizar-lista]").ClickAsync(new());
        await _mediador.EnEspera.Task.WaitAsync(Plazo);
        _reloj.Avanzar(TimeSpan.FromMinutes(4));
        _mediador.Presentes = _ => Lista(Pau());

        suelta.SetResult();
        await actualizacion.WaitAsync(Plazo);

        cut.WaitForAssertion(() => Nombres(cut).Should().Equal("Pau Serra Vidal"), Plazo);
        cut.Find("h1").TextContent.Should().Be("Lista del 04/10/2026 a las 14:00");
        // Se ha podido actualizar, aunque tarde: no se dice que haya fallado.
        cut.Find("[data-pieza=presentes-aviso]").TextContent.Should().NotContain("No se ha podido actualizar");
        cut.Find("[data-pieza=presentes-actualizada]").TextContent.Should().Be("Actualizado a las 14:00");
    }

    // Tras una lista que llegó tarde, la página oculta (no se relee) y las consultas que no contestan.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Tras_una_lista_que_llego_tarde_si_no_llega_otra_se_dice_que_no_se_ha_podido_actualizar(bool seCuelga)
    {
        ConReloj(visible: seCuelga);
        var cut = await AbrirAsync();
        var suelta = RetenerLaSiguienteLista();
        var actualizacion = cut.Find("[data-accion=actualizar-lista]").ClickAsync(new());
        await _mediador.EnEspera.Task.WaitAsync(Plazo);
        _reloj.Avanzar(TimeSpan.FromMinutes(4));
        suelta.SetResult();
        await actualizacion.WaitAsync(Plazo);
        cut.Find("[data-pieza=presentes-aviso]").TextContent.Should().NotContain("No se ha podido actualizar");
        var colgada = seCuelga ? RetenerLaSiguienteLista() : null;

        if (seCuelga)
        {
            PasaUnMinuto();
            cut.WaitForState(() => _mediador.Retener is null, Plazo);
        }
        // Colgada, sin llegar a los dos minutos de espera: pasados, el ciclo pide otra y el aviso se retira.
        _reloj.Avanzar(TimeSpan.FromSeconds(seCuelga ? 90 : 130));

        cut.WaitForAssertion(() => cut.Find("[data-pieza=presentes-aviso]").TextContent.Should().Contain("No se ha podido actualizar la lista."), Plazo);
        colgada?.SetResult();
    }

    [Fact]
    public async Task Si_la_hora_del_servidor_retrocede_la_lista_se_da_por_atrasada_igual()
    {
        ConReloj(visible: false);
        var cut = await AbrirAsync();

        _reloj.CorreccionDePared = TimeSpan.FromHours(-1);
        _reloj.Avanzar(TimeSpan.FromMinutes(3));

        cut.WaitForAssertion(() => cut.Find("h1").TextContent.Should().Be("Lista del 04/10/2026 a las 14:00"), Plazo);
    }

    [Fact]
    public async Task Dos_vueltas_seguidas_a_la_pagina_piden_una_sola_lista()
    {
        ConReloj();
        var cut = await AbrirAsync();
        var suelta = RetenerLaSiguienteLista();
        var primera = cut.InvokeAsync(() => cut.Instance.AlVolverAVerseAsync());
        await _mediador.EnEspera.Task.WaitAsync(Plazo);

        await cut.InvokeAsync(() => cut.Instance.AlVolverAVerseAsync()).WaitAsync(Plazo);
        _mediador.Presentes = _ => Lista(Pau());
        suelta.SetResult();
        await primera.WaitAsync(Plazo);

        Enviadas<ObtenerPresentesAhoraEnPorteriaQuery>().Should().HaveCount(2, "la de abrir y una sola al volver");
        cut.WaitForAssertion(() => Nombres(cut).Should().Equal("Pau Serra Vidal"), Plazo);
    }

    [Fact]
    public async Task Al_volver_a_verse_una_lista_pasada_de_plazo_se_dice_antes_de_que_llegue_la_nueva()
    {
        Services.AddSingleton<TimeProvider>(_reloj);
        var preguntada = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var consulta = JSInterop.SetupModule("./js/visibilidad-pagina.js").Setup<bool>("puedeRefrescarListado", _ =>
        {
            preguntada.TrySetResult();
            return true;
        });
        consulta.SetResult(false);
        var cut = await AbrirAsync();
        // Leída a las 14:00:05: a los dos minutos justos aún no toca mirarla, y la vigilancia de antigüedad pasa cada diez segundos.
        _reloj.Avanzar(TimeSpan.FromSeconds(5));
        await cut.Find("[data-accion=actualizar-lista]").ClickAsync(new());
        foreach (var hasta in new[] { 55, 60 })
        {
            preguntada = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _reloj.Avanzar(TimeSpan.FromSeconds(hasta));
            await preguntada.Task.WaitAsync(Plazo);
            await cut.InvokeAsync(() => { });
        }
        _reloj.Avanzar(TimeSpan.FromSeconds(7));
        await cut.InvokeAsync(() => { });
        cut.Find("h1").TextContent.Should().Contain("Dentro ahora", "nadie la ha mirado desde que pasó el plazo");
        consulta.SetResult(true);
        var suelta = RetenerLaSiguienteLista();

        var vuelta = cut.InvokeAsync(() => cut.Instance.AlVolverAVerseAsync());
        await _mediador.EnEspera.Task.WaitAsync(Plazo);

        cut.WaitForAssertion(() => cut.Find("h1").TextContent.Should().Be("Lista del 04/10/2026 a las 14:00"), Plazo);
        suelta.SetResult();
        await vuelta.WaitAsync(Plazo);
    }

    [Fact]
    public async Task Con_dos_entradas_que_solo_se_diferencian_en_los_espacios_tambien_avisa()
    {
        _mediador.Presentes = _ => Lista(Lucia(), OtraLucia() with { Trabajador = "Lucía  Ferrer Gil" });

        var cut = await ElegirAsync(await AbrirAsync());

        cut.FindAll(AvisoDeEntradasIguales).Should().ContainSingle();
    }

    [Fact]
    public async Task Al_volver_a_verse_la_pagina_se_relee_sin_esperar_al_minuto()
    {
        ConReloj();
        var cut = await AbrirAsync();
        _mediador.Presentes = _ => Lista(Pau());

        await cut.InvokeAsync(() => cut.Instance.AlVolverAVerseAsync());

        cut.WaitForAssertion(() => Nombres(cut).Should().Equal("Pau Serra Vidal"), Plazo);
        Enviadas<ObtenerPresentesAhoraEnPorteriaQuery>().Should().HaveCount(2);
        cut.Find("h1").TextContent.Should().Contain("Dentro ahora");
    }

    [Fact]
    public async Task Una_Empresa_contratista_sin_nombre_se_dice_en_la_lista_y_en_la_copia()
    {
        _mediador.Presentes = _ => Lista(Lucia() with { EmpresaContratista = null });

        var cut = await AbrirAsync();

        cut.Find("[data-pieza=presentes-lista] [data-dato=empresa]").TextContent.Should().Be("Empresa no disponible");
        cut.Find("[data-copia=empresa]").TextContent.Should().Be("Empresa no disponible");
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
    [InlineData("es-ES", true, "En esa lista no constaba ninguna entrada abierta", "No consta ninguna entrada abierta")]
    [InlineData("es-ES", false, "No hubo coincidencias en esa lista", "No consta dentro")]
    [InlineData("ca-ES", true, "En aquella llista no constava cap entrada oberta", "No consta cap entrada oberta")]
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
            .And.NotContain("No consta ninguna entrada abierta").And.Contain("La lista no se ha cargado");
    }

    [Theory]
    [InlineData("es-ES", "No consta dentro en la lista de las 14:00", "Puede faltar quien haya entrado después de esa hora")]
    [InlineData("ca-ES", "No consta a dins a la llista de les 14:00", "Hi pot faltar qui hagi entrat després d'aquesta hora")]
    public Task Sin_coincidencias_habla_de_la_lista_leida_a_su_hora_y_no_de_lo_que_consta_ahora(
        string cultura, string titulo, string aviso) => EnCulturaAsync(cultura, async () =>
    {
        ConReloj();
        var cut = await AbrirAsync();

        cut.Find("input[type=search]").Input("Zutano");

        cut.WaitForAssertion(() => cut.Find("[data-pieza=presentes-no-consta]").TextContent
            .Should().Contain(titulo).And.Contain(aviso), Plazo);
    });

    [Fact]
    public async Task Si_la_vigilancia_del_corte_no_se_pudo_preparar_al_abrir_se_reintenta_al_releer_y_solo_una_vez()
    {
        ConReloj();
        _modulo.FallosAlImportarLaVigilancia = 1;
        var cut = await AbrirAsync();
        _moduloConexion.Invocations["vigilar"].Should().BeEmpty();

        PasaUnMinuto();

        cut.WaitForAssertion(() => _moduloConexion.Invocations["vigilar"].Should().ContainSingle(), Plazo);
        _mediador.Presentes = _ => Lista(Pau());
        PasaUnMinuto();
        cut.WaitForAssertion(() => Nombres(cut).Should().Equal("Pau Serra Vidal"), Plazo);
        _moduloConexion.Invocations["vigilar"].Should().ContainSingle();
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
        "Sin conexión.", "Actualizando la lista. Hasta que llegue la nueva no se pueden registrar entradas ni salidas.",
        "No recargues ni cierres esta página: perderías la lista hasta que vuelva la conexión.",
        "Solo para consultar. Hasta que vuelva la conexión no se pueden registrar entradas ni salidas.")]
    [InlineData("ca-ES", "A dins a les 14:00 · 2|A dins ahir a les 14:00 · 2|A dins el 04/10/2026 a les 14:00 · 2",
        "Llista d'avui, 14:00. Falten les entrades i sortides posteriors.|Llista d'ahir, 14:00. Falten les entrades i sortides posteriors.|Llista del 04/10/2026, 14:00. Falten les entrades i sortides posteriors.",
        "Sense connexió.", "S'està actualitzant la llista. Fins que arribi la nova no es poden registrar entrades ni sortides.",
        "No tornis a carregar ni tanquis aquesta pàgina: perdries la llista fins que torni la connexió.",
        "Només per consultar. Fins que torni la connexió no es poden registrar entrades ni sortides.")]
    public Task La_copia_lleva_la_lista_entera_con_su_hora_y_ninguna_accion(
        string cultura, string titulos, string horas, string aviso, string actualizando, string noRecargar, string ayuda) => EnCulturaAsync(cultura, async () =>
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
        copia.QuerySelector("[data-cuando=actualizando]")!.TextContent.Should().Be(actualizando);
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
            .Should().Contain("A esa hora no constaba ninguna entrada abierta. Puede haber personas en el Centro y el sistema no lo sabe.")
            .And.NotContain("· 0"), Plazo);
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
    public async Task Al_despertar_sin_que_hubiera_corte_no_dice_que_la_conexion_se_haya_recuperado()
    {
        var cut = await AbrirAsync();
        _mediador.Presentes = _ => Lista(Pau());

        (await VuelveLaConexionAsync(cut, huboCorte: false)).Should().BeTrue();

        Nombres(cut).Should().Equal("Pau Serra Vidal");
        cut.Markup.Should().NotContain("Conexión recuperada");
        cut.Find("[data-pieza=presentes-actualizada]").TextContent.Should().StartWith("Actualizado a las");
    }

    [Fact]
    public async Task El_refresco_de_cada_minuto_no_deja_sin_efecto_la_lectura_que_espera_el_navegador()
    {
        ConReloj();
        var cut = await AbrirAsync();
        var suelta = RetenerLaSiguienteLista();
        var vuelta = VuelveLaConexionAsync(cut);
        await _mediador.EnEspera.Task.WaitAsync(Plazo);

        await cut.InvokeAsync(() => cut.Instance.AlVolverAVerseAsync()).WaitAsync(Plazo);
        suelta.SetResult();

        (await vuelta.WaitAsync(Plazo)).Should().BeTrue("si no, la copia sigue a la vista hasta el siguiente intento");
        Enviadas<ObtenerPresentesAhoraEnPorteriaQuery>().Should().HaveCount(2);

        // Terminada, el refresco sigue como siempre.
        await cut.InvokeAsync(() => cut.Instance.AlVolverAVerseAsync());
        Enviadas<ObtenerPresentesAhoraEnPorteriaQuery>().Should().HaveCount(3);
    }

    [Fact]
    public async Task Si_la_lectura_que_espera_el_navegador_no_contesta_se_deja_de_esperar_y_la_copia_se_sigue_actualizando()
    {
        ConReloj();
        var cut = await AbrirAsync();
        var suelta = RetenerLaSiguienteLista();
        var vuelta = VuelveLaConexionAsync(cut);
        await _mediador.EnEspera.Task.WaitAsync(Plazo);
        _mediador.Presentes = _ => Lista(Pau());

        _reloj.Avanzar(TimeSpan.FromMinutes(2));

        (await vuelta.WaitAsync(Plazo)).Should().BeFalse("el navegador conserva la copia y vuelve a pedirla");
        PasaUnMinuto();
        cut.WaitForAssertion(() => NombresDeLaCopia(cut).Should().Equal("Pau Serra Vidal"), Plazo);
        suelta.SetResult();
    }

    [Fact]
    public async Task Al_acabar_una_vuelta_anterior_el_refresco_no_deja_sin_efecto_la_lectura_de_la_ultima()
    {
        ConReloj();
        var cut = await AbrirAsync();
        var primera = RetenerLaSiguienteLista();
        var anterior = VuelveLaConexionAsync(cut);
        await _mediador.EnEspera.Task.WaitAsync(Plazo);
        var segunda = RetenerLaSiguienteLista();
        var ultima = VuelveLaConexionAsync(cut);
        cut.WaitForState(() => _mediador.Retener is null, Plazo);
        primera.SetResult();
        (await anterior.WaitAsync(Plazo)).Should().BeFalse();

        await cut.InvokeAsync(() => cut.Instance.AlVolverAVerseAsync()).WaitAsync(Plazo);
        segunda.SetResult();

        (await ultima.WaitAsync(Plazo)).Should().BeTrue();
        Enviadas<ObtenerPresentesAhoraEnPorteriaQuery>().Should().HaveCount(3);
    }

    [Fact]
    public async Task Una_vuelta_del_Centro_anterior_sin_contestar_no_frena_el_refresco_del_nuevo()
    {
        ConReloj();
        var cut = await AbrirAsync();
        var suelta = RetenerLaSiguienteLista();
        var vuelta = VuelveLaConexionAsync(cut);
        await _mediador.EnEspera.Task.WaitAsync(Plazo);
        _mediador.Presentes = _ => new(OtroCentroId, "Otra planta", 1, [], [Pau()]);
        cut.Render(p => p.Add(c => c.CentroId, OtroCentroId));
        cut.WaitForAssertion(() => Nombres(cut).Should().Equal("Pau Serra Vidal"), Plazo);
        var antes = Enviadas<ObtenerPresentesAhoraEnPorteriaQuery>().Count();

        await cut.InvokeAsync(() => cut.Instance.AlVolverAVerseAsync()).WaitAsync(Plazo);

        Enviadas<ObtenerPresentesAhoraEnPorteriaQuery>().Should().HaveCount(antes + 1);
        suelta.SetResult();
        (await vuelta.WaitAsync(Plazo)).Should().BeFalse();
    }

    [Fact]
    public async Task Un_aviso_del_navegador_que_llega_con_la_pagina_ya_cerrada_no_hace_nada()
    {
        ConReloj();
        var cut = await AbrirAsync();
        await cut.InvokeAsync(async () => await ((IAsyncDisposable)cut.Instance).DisposeAsync());

        await cut.InvokeAsync(() => cut.Instance.AlVolverAVerseAsync());

        (await VuelveLaConexionAsync(cut)).Should().BeFalse();
        Enviadas<ObtenerPresentesAhoraEnPorteriaQuery>().Should().ContainSingle();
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
    public async Task La_copia_conserva_el_aviso_de_la_salida_sin_confirmar_hasta_que_una_lectura_posterior_responde()
    {
        var cut = await ElegirAsync(await AbrirAsync());
        _mediador.Salida = () => throw new HttpRequestException("respuesta perdida");
        await cut.Find("[data-accion=registrar-salida-sin-carne]").ClickAsync(new());
        cut.WaitForElement("[data-resultado=SinConfirmar]", Plazo);

        _mediador.Presentes = _ => throw new HttpRequestException("corte de red simulado");
        await cut.Find("[data-accion=volver-a-la-lista]").ClickAsync(new());
        cut.WaitForElement("[data-pieza=presentes-error]", Plazo);
        cut.Find("[data-pieza=presentes-salida-pendiente]").TextContent.Should().Contain("No se ha podido confirmar la salida de Lucía Ferrer Gil.");

        _mediador.Presentes = _ => Lista(Pau());
        await cut.Find("[data-accion=actualizar-lista]").ClickAsync(new());
        cut.WaitForAssertion(() => cut.FindAll("[data-pieza=presentes-salida-pendiente]").Should().BeEmpty(), Plazo);
    }

    [Fact]
    public async Task Una_lectura_pedida_antes_de_una_salida_sin_respuesta_no_quita_su_aviso()
    {
        var cut = await ElegirAsync(await AbrirAsync());
        var suelta = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _mediador.Retener = (r => r is ObtenerPresentesAhoraEnPorteriaQuery, suelta);
        var anterior = VuelveLaConexionAsync(cut);
        _mediador.Salida = () => throw new HttpRequestException("respuesta perdida");

        await cut.Find("[data-accion=registrar-salida-sin-carne]").ClickAsync(new());
        cut.WaitForElement("[data-resultado=SinConfirmar]", Plazo);
        suelta.SetResult();
        (await anterior).Should().BeTrue();

        _mediador.Presentes = _ => throw new HttpRequestException("corte de red simulado");
        await cut.Find("[data-accion=volver-a-la-lista]").ClickAsync(new());
        cut.WaitForElement("[data-pieza=presentes-error]", Plazo);
        cut.Find("[data-pieza=presentes-salida-pendiente]").TextContent.Should().Contain("No se ha podido confirmar la salida de Lucía Ferrer Gil.");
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
    [InlineData("es-ES", "Lista del 04/10/2026 a las 14:00, tras la salida · 0", "Tras descontar la salida, la lista quedó vacía. Puede haber personas en el Centro y el sistema no lo sabe.", "A esa hora no constaba ninguna entrada abierta.")]
    [InlineData("ca-ES", "Llista del 04/10/2026 a les 14:00, després de la sortida · 0", "Després de descomptar la sortida, la llista va quedar buida. Hi pot haver persones al Centre i el sistema no ho sap.", "A aquella hora no constava cap entrada oberta.")]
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
