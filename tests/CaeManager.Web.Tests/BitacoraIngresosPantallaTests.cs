using System.Globalization;
using System.Reflection;
using System.Security.Claims;
using Bunit;
using CaeManager.Application.Comercial.LineaOutbound;
using CaeManager.Application.Common;
using CaeManager.Application.Inbound.AccesoFisico.Bitacora;
using CaeManager.Application.Inbound.AccesoFisico.Informes;
using CaeManager.Application.Inbound.ContratosAcceso.Queries.ObtenerContratosAcceso;
using CaeManager.Application.Tenants.Queries.ObtenerPerfilVocabularioActual;
using CaeManager.Domain.Common;
using CaeManager.Domain.Tenants;
using CaeManager.Infrastructure.Identity;
using CaeManager.Web.Components.DesignSystem;
using CaeManager.Web.Features.Inbound.AccesoFisico;
using CaeManager.Web.Features.Inbound.AccesoFisico.Pages;
using CaeManager.Web.Services.Autorizacion;
using FluentAssertions;
using MediatR;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Forms;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection;

namespace CaeManager.Web.Tests;

/// <summary>
/// Pantalla de la bitácora de ingresos (AF-08b, tarjeta 43): los filtros llegan a la consulta, «Sin salida» se pinta, la
/// paginación es la del servidor y la exportación lleva los mismos filtros que la tabla, de modo que la cifra de la pantalla es la
/// del fichero. Los datos son de prueba: la pantalla solo enseña lo que devuelve la consulta.
/// </summary>
public class BitacoraIngresosPantallaTests : BunitContext
{
    private static readonly Guid CentroId = Guid.Parse("bbbbbbbb-0000-0000-0000-000000000001");
    private static readonly Guid EmpresaId = Guid.Parse("cccccccc-0000-0000-0000-000000000001");

    public BitacoraIngresosPantallaTests()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        Services.AddLocalization();
        this.ConRolDeEscritura();
    }

    // Las fechas editadas en noviembre deben diferir de ambos extremos iniciales.
    private static readonly DateOnly HastaPorDefecto = new(2026, 12, 23);
    private static readonly DateTime EntradaUtc = RelojDePrueba.Fijo.GetUtcNow().UtcDateTime;

    private static DateOnly DesdePorDefecto => HastaPorDefecto.AddDays(-29);

    private static IngresoBitacoraDto Ingreso(string trabajador, DateTime entradaUtc, DateTime? salidaUtc, string? empresa = "Montajes Moncayo S.L.") =>
        new()
        {
            EntradaId = Guid.NewGuid(),
            EntradaUtc = entradaUtc,
            SalidaUtc = salidaUtc,
            Trabajador = trabajador,
            EmpresaContratistaId = EmpresaId,
            EmpresaContratista = empresa,
            CentroId = CentroId,
            Centro = "Planta Zaragoza Norte",
        };

    private sealed class MediadorDePrueba : IMediator
    {
        public IReadOnlyList<IngresoBitacoraDto> Ingresos { get; init; } = [];

        public int Total { get; init; }

        public int SinSalida { get; init; }

        public bool FallaLaBitacora { get; set; }

        public string? NombreEmpresa { get; set; } = "Montajes Moncayo S.L.";

        public InformePermanenciaDto Informe { get; set; } = InformePermanenciaDto.Vacio(new DateOnly(2026, 11, 2), new DateOnly(2026, 11, 13));

        /// <summary>Retiene la respuesta de una consulta hasta que el test la suelta.</summary>
        public Func<ObtenerBitacoraIngresosQuery, Task>? Compuerta { get; set; }

        /// <summary>Las filas de cada consulta; por omisión, siempre las mismas.</summary>
        public Func<ObtenerBitacoraIngresosQuery, IReadOnlyList<IngresoBitacoraDto>>? Selector { get; set; }

        public ListaSegura<object> Enviadas { get; } = [];

        public ObtenerBitacoraIngresosQuery UltimaConsulta =>
            Enviadas.OfType<ObtenerBitacoraIngresosQuery>().Last();

        public async Task<TResponse> Send<TResponse>(IRequest<TResponse> request, CancellationToken cancellationToken = default)
        {
            await Task.Yield();
            Enviadas.Add(request);
            if (request is ObtenerBitacoraIngresosQuery retenida && Compuerta is not null)
                await Compuerta(retenida);
            return (TResponse)(request switch
            {
                ObtenerBitacoraIngresosQuery when FallaLaBitacora => throw new InvalidOperationException("sin bitácora"),
                ObtenerBitacoraIngresosQuery { SoloOpciones: true } => new BitacoraIngresosDto(
                    new ResultadoPaginado<IngresoBitacoraDto>([], 0, 1, 25), 0)
                {
                    Centros = [new(CentroId, "Planta Zaragoza Norte"), new(Guid.NewGuid(), "Nave sur")],
                    EmpresasContratistas = [new(EmpresaId, NombreEmpresa), new(Guid.NewGuid(), "Instalaciones del Sur")],
                },
                ObtenerBitacoraIngresosQuery q => new BitacoraIngresosDto(
                    new ResultadoPaginado<IngresoBitacoraDto>(Selector?.Invoke(q) ?? Ingresos, Total, q.Pagina, q.TamanoPagina), SinSalida),
                ObtenerInformePermanenciaQuery => Informe,
                ObtenerPerfilVocabularioActualQuery => (object)PerfilVocabularioTenant.Consultora,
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

    private sealed class AntiforgeryFalso : AntiforgeryStateProvider
    {
        public override AntiforgeryRequestToken? GetAntiforgeryToken() => null;
    }

    private sealed class UsuarioActualFalso : ICurrentUserService
    {
        public Task<Guid?> ObtenerUsuarioActualIdAsync() => Task.FromResult<Guid?>(Guid.NewGuid());
        public Task<string?> ObtenerRolOrigenAsync() => ObtenerRolEfectivoAsync();
        public Task<string?> ObtenerRolEfectivoAsync() => Task.FromResult<string?>("Administrador");
        public Task<Guid?> ObtenerTenantOrigenIdAsync() => Task.FromResult<Guid?>(Guid.NewGuid());
        public Task<bool> TieneDobleFactorActivoAsync() => Task.FromResult(true);
    }

    private MediadorDePrueba Preparar(IReadOnlyList<IngresoBitacoraDto>? ingresos = null, int? total = null, int sinSalida = 0)
    {
        ingresos ??= [];
        var mediador = new MediadorDePrueba { Ingresos = ingresos, Total = total ?? ingresos.Count, SinSalida = sinSalida };
        Services.AddScoped<IMediator>(_ => mediador);
        Services.AddScoped<ToastService>();
        Services.AddScoped<ITenantActual>(_ => new SeleccionEmpresaGestionadaDePrueba());
        Services.AddScoped<ICurrentUserService, UsuarioActualFalso>();
        Services.AddSingleton<AntiforgeryStateProvider>(new AntiforgeryFalso());
        return mediador;
    }

    private async Task<IRenderedComponent<BitacoraIngresos>> CargadaAsync()
    {
        var cut = Render<BitacoraIngresos>();
        await cut.WaitForStateAsync(() => !cut.Markup.Contains("esqueleto-lista"), TimeSpan.FromSeconds(5));
        return cut;
    }

    // El delegado devuelve la carga entera (CambiarFiltroAsync devuelve CargarAsync): al volver, la consulta ya se hizo.
    private static async Task Cambiar(IRenderedComponent<BitacoraIngresos> cut, Func<Task> cambio)
    {
        await cut.InvokeAsync(cambio);
        await cut.WaitForStateAsync(() => !cut.Markup.Contains("esqueleto-lista"), TimeSpan.FromSeconds(5));
    }

    private static IRenderedComponent<CampoTexto> Buscador(IRenderedComponent<BitacoraIngresos> cut) =>
        cut.FindComponents<CampoTexto>().First(c => c.Instance.Placeholder == "Filtrar por Trabajador");

    private static IRenderedComponent<PastillaFiltro> Pastilla(IRenderedComponent<BitacoraIngresos> cut, string etiqueta) =>
        cut.FindComponents<PastillaFiltro>().First(p => p.Instance.Etiqueta == etiqueta);

    private static IRenderedComponent<CampoTexto> Campo(IRenderedComponent<BitacoraIngresos> cut, string etiqueta) =>
        cut.FindComponents<CampoTexto>().First(c => c.Instance.Etiqueta == etiqueta);

    // ------------------------------------------------------------ Lectura

    [Fact]
    public async Task Pinta_las_filas_con_las_horas_y_marca_la_entrada_sin_salida()
    {
        using var reloj = RelojDePrueba.FijarDia();
        // Invierno: la hora peninsular es UTC+1.
        var cerrada = Ingreso("Ana Pérez", new DateTime(2026, 11, 20, 7, 0, 0, DateTimeKind.Utc), new DateTime(2026, 11, 20, 15, 5, 0, DateTimeKind.Utc));
        var abierta = Ingreso("Luis Gil", new DateTime(2026, 11, 20, 9, 30, 0, DateTimeKind.Utc), null, empresa: null);
        Preparar([abierta, cerrada], total: 2, sinSalida: 1).NombreEmpresa = null;

        var cut = await CargadaAsync();

        var filas = cut.FindAll("tbody tr");
        filas.Should().HaveCount(2);
        var cerradaTexto = filas.Single(f => f.GetAttribute("data-ingreso") == cerrada.EntradaId.ToString()).TextContent;
        cerradaTexto.Should().Contain("20/11/2026").And.Contain("08:00").And.Contain("16:05").And.Contain("8 h 05").And.Contain("Ana Pérez");
        cerradaTexto.Should().NotContain("Sin salida");
        var abiertaTexto = filas.Single(f => f.GetAttribute("data-ingreso") == abierta.EntradaId.ToString()).TextContent;
        abiertaTexto.Should().Contain("Sin salida").And.Contain("Luis Gil").And.Contain("Empresa no disponible");
        cut.FindComponents<EstadoFila>().Select(e => (e.Instance.Texto, e.Instance.Correcto, e.Instance.Motivo))
            .Should().Equal(("Sin salida", false, "No suma horas"), ("Completo", true, null));
        Pastilla(cut, "Empresa contratista").Instance.Opciones.Select(o => o.Texto).Should().Contain("Empresa no disponible");
        cut.Find("[data-pieza=resumen-bitacora]").TextContent.Should().Contain("Registros: 2").And.Contain("Entradas sin salida: 1");
    }

    [Theory]
    [InlineData("es-ES")]
    [InlineData("ca-ES")]
    public async Task La_tabla_distingue_la_medianoche_y_las_dos_horas_iguales_de_otono(string idioma)
    {
        using var reloj = RelojDePrueba.FijarDia();
        var anterior = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(idioma);
            var noche = new DateTime(2026, 11, 20, 22, 59, 0, DateTimeKind.Utc);
            var cambio = new DateTime(2026, 10, 25, 0, 30, 0, DateTimeKind.Utc);
            Preparar(
            [
                Ingreso("Ana Pérez", noche, noche.AddMinutes(1)),
                Ingreso("Luis Gil", cambio, cambio.AddHours(1))
            ]);

            var filas = (await CargadaAsync()).FindAll("tbody tr");
            filas[0].QuerySelectorAll("td").Take(4).Select(c => c.TextContent.Trim())
                .Should().Equal("20/11/2026", "23:59", "21/11/2026 00:00", "0 h 01");
            filas[1].QuerySelectorAll("td").Take(4).Select(c => c.TextContent.Trim())
                .Should().Equal("25/10/2026", "02:30 UTC+02:00", "02:30 UTC+01:00", "1 h 00");
        }
        finally
        {
            CultureInfo.CurrentUICulture = anterior;
        }
    }

    [Fact]
    public async Task Una_salida_registrada_sin_carne_sale_rotulada_y_sigue_completa()
    {
        using var reloj = RelojDePrueba.FijarDia();
        var entrada = new DateTime(2026, 11, 20, 7, 0, 0, DateTimeKind.Utc);
        Preparar([Ingreso("Ana Pérez", entrada, entrada.AddHours(8)) with { SalidaSinCarne = true }], total: 1);

        (await CargadaAsync()).FindComponents<EstadoFila>().Select(e => (e.Instance.Texto, e.Instance.Correcto, e.Instance.Motivo))
            .Should().Equal(("Completo", true, "Salida sin carné"));
    }

    [Fact]
    public async Task Al_abrir_pide_los_ultimos_30_dias_y_el_rango_se_ve_y_se_puede_editar()
    {
        using var reloj = RelojDePrueba.FijarDia();
        var mediador = Preparar([Ingreso("Ana Pérez", EntradaUtc, null)]);

        var cut = await CargadaAsync();

        mediador.UltimaConsulta.Should().Be(new ObtenerBitacoraIngresosQuery(
            Desde: DesdePorDefecto, Hasta: HastaPorDefecto, Pagina: 1, TamanoPagina: 20, ConRecuentos: true));
        Campo(cut, "Desde").Instance.Valor.Should().Be(BitacoraIngresosUi.Dia(DesdePorDefecto));
        Campo(cut, "Hasta").Instance.Valor.Should().Be(BitacoraIngresosUi.Dia(HastaPorDefecto));
        cut.FindComponents<ChipFiltro>().Should().BeEmpty("el rango de partida no es un filtro que quitar");
    }

    private sealed class RelojQueAvanza(DateTimeOffset ahora) : TimeProvider
    {
        public DateTimeOffset Ahora { get; set; } = ahora;

        public override DateTimeOffset GetUtcNow() => Ahora;
    }

    // Los recuentos son del periodo, no del historial: una entrada anterior sin salida no está en la cifra.
    [Theory]
    [InlineData("es-ES", "Del 24/11/2026 al 23/12/2026 · Registros: 2 · Entradas sin salida: 1")]
    [InlineData("ca-ES", "Del 24/11/2026 al 23/12/2026 · Registres: 2 · Entrades sense sortida: 1")]
    public async Task El_recuento_dice_el_periodo_que_cuenta(string idioma, string texto)
    {
        using var reloj = RelojDePrueba.FijarDia();
        var anterior = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(idioma);
            Preparar([Ingreso("Ana Pérez", new DateTime(2026, 12, 22, 7, 0, 0, DateTimeKind.Utc), null)], total: 2, sinSalida: 1);

            (await CargadaAsync()).Find("[data-pieza=resumen-bitacora]").TextContent.Should().Be(texto);
        }
        finally { CultureInfo.CurrentUICulture = anterior; }
    }

    // 22:59 UTC son las 23:59 en Madrid: dos minutos después ha cambiado el día de negocio y el de UTC no.
    [Theory]
    [InlineData(null, null, "2026-11-25", "2026-12-24")]
    [InlineData("Desde", "2026-12-01", "2026-12-01", "2026-12-23")]
    [InlineData("Hasta", "2026-12-20", "2026-11-24", "2026-12-20")]
    public async Task Al_cambiar_de_dia_con_la_pantalla_abierta_el_rango_avanza_si_nadie_ha_cambiado_las_fechas(
        string? campo, string? valor, string desde, string hasta)
    {
        var reloj = new RelojQueAvanza(new(2026, 12, 23, 22, 59, 0, TimeSpan.Zero));
        using var fijado = DiaDeNegocio.FijarRelojEnEsteFlujo(reloj);
        var mediador = Preparar([Ingreso("Ana Pérez", new DateTime(2026, 12, 22, 7, 0, 0, DateTimeKind.Utc), null)]);
        var cut = await CargadaAsync();
        mediador.UltimaConsulta.Should().Match<ObtenerBitacoraIngresosQuery>(q =>
            q.Desde == new DateOnly(2026, 11, 24) && q.Hasta == new DateOnly(2026, 12, 23));
        if (campo is not null)
            await Cambiar(cut, () => Campo(cut, campo).Instance.ValorChanged.InvokeAsync(valor!));

        reloj.Ahora = reloj.Ahora.AddMinutes(2);
        await Cambiar(cut, () => Buscador(cut).Instance.ValorChanged.InvokeAsync("ana"));

        mediador.UltimaConsulta.Desde.Should().Be(DateOnly.Parse(desde));
        mediador.UltimaConsulta.Hasta.Should().Be(DateOnly.Parse(hasta));
        Campo(cut, "Desde").Instance.Valor.Should().Be(desde);
        Campo(cut, "Hasta").Instance.Valor.Should().Be(hasta);
        cut.FindComponents<ChipFiltro>().Select(c => c.Instance.Etiqueta.Split(':')[0])
            .Where(e => e is "Desde" or "Hasta").Should().Equal(campo is null ? Array.Empty<string>() : [campo]);
    }

    [Theory]
    [InlineData("Desde", false)]
    [InlineData("Hasta", false)]
    [InlineData("Desde", true)]
    [InlineData("Hasta", true)]
    public async Task Una_fecha_borrada_se_pide_y_no_se_consulta_ni_se_ofrece_exportar(string campo, bool resumen)
    {
        using var reloj = RelojDePrueba.FijarDia();
        var mediador = PrepararInforme();
        var cut = await CargadaAsync();
        if (resumen)
        {
            await cut.Find("button[data-vista=resumen]").ClickAsync(new MouseEventArgs());
            cut.Find("table[data-tabla=resumen]");
        }
        var enviadas = mediador.Enviadas.Count;

        await Cambiar(cut, () => Campo(cut, campo).Instance.ValorChanged.InvokeAsync(string.Empty));

        cut.Markup.Should().Contain("Elige el rango de fechas").And.Contain("indica Desde y Hasta");
        cut.FindAll("tbody tr").Should().BeEmpty();
        cut.FindAll("a[download]").Should().BeEmpty();
        cut.FindComponent<CabeceraListado>().Instance.Menu.Should().BeNull("sin las dos fechas tampoco se ofrece el CSV");
        mediador.Enviadas.Should().HaveCount(enviadas, "sin las dos fechas no se lee nada");

        await cut.Find("button.limpiar-filtros-barra").ClickAsync(new MouseEventArgs());

        cut.FindAll("tbody tr").Should().NotBeEmpty();
        Campo(cut, campo).Instance.Valor.Should().Be(BitacoraIngresosUi.Dia(campo == "Desde" ? DesdePorDefecto : HastaPorDefecto));
    }

    [Fact]
    public async Task Sin_registros_y_sin_filtros_lo_dice_y_con_filtros_ofrece_quitarlos()
    {
        using var reloj = RelojDePrueba.FijarDia();
        Preparar();

        var cut = await CargadaAsync();

        cut.Markup.Should().Contain("Sin registros en estas fechas").And.NotContain("Quitar los filtros");
    }

    [Fact]
    public async Task Con_filtros_y_sin_coincidencias_dice_sin_resultados_y_ofrece_quitarlos()
    {
        using var reloj = RelojDePrueba.FijarDia();
        var mediador = Preparar();
        var cut = await CargadaAsync();

        await Cambiar(cut, () => Buscador(cut).Instance.ValorChanged.InvokeAsync("nadie"));

        cut.Markup.Should().Contain("Sin resultados").And.NotContain("Sin registros en estas fechas");
        cut.FindAll("button").Count(b => b.TextContent.Trim() == "Quitar los filtros").Should().Be(1);
        mediador.UltimaConsulta.Trabajador.Should().Be("nadie");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Una_respuesta_que_llega_tarde_no_pisa_la_del_filtro_actual(bool retrasarOpciones)
    {
        using var reloj = RelojDePrueba.FijarDia();
        var suelta = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var mediador = Preparar([Ingreso("Base", EntradaUtc, null)]);
        mediador.Selector = q => [Ingreso(q.Trabajador == "lenta" ? "Fila Lenta" : "Fila Rapida", EntradaUtc, null)];
        var retenida = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        mediador.Compuerta = q =>
        {
            if (q.Trabajador != "lenta" || q.SoloOpciones != retrasarOpciones)
                return Task.CompletedTask;
            retenida.TrySetResult();
            return suelta.Task;
        };
        var cut = await CargadaAsync();

        List<string> centros;
        int enviadas;
        var lenta = cut.InvokeAsync(() => Buscador(cut).Instance.ValorChanged.InvokeAsync("lenta"));
        try
        {
            await retenida.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await Cambiar(cut, () => Buscador(cut).Instance.ValorChanged.InvokeAsync("rapida"));
            centros = Pastilla(cut, "Centro").Instance.Opciones.Select(o => o.Valor).ToList();
            enviadas = mediador.Enviadas.Count;
        }
        finally
        {
            suelta.TrySetResult();
            await lenta;
        }

        mediador.Enviadas.Should().HaveCount(enviadas, "las opciones tardías no deben lanzar otra lectura de filas");
        cut.Markup.Should().Contain("Fila Rapida").And.NotContain("Fila Lenta");
        Pastilla(cut, "Centro").Instance.Opciones.Select(o => o.Valor).Should().Equal(centros);
    }

    [Fact]
    public async Task Una_pagina_que_ya_no_existe_vuelve_a_pedir_la_ultima()
    {
        using var reloj = RelojDePrueba.FijarDia();
        var mediador = Preparar([Ingreso("Ana Pérez", EntradaUtc, null)], total: 30);
        mediador.Selector = q => q.Pagina > 2 ? [] : [Ingreso("Ana Pérez", EntradaUtc, null)];
        var cut = await CargadaAsync();

        await Cambiar(cut, () => cut.FindComponent<PaginadorSimple>().Instance.PaginaActualChanged.InvokeAsync(4));

        mediador.UltimaConsulta.Pagina.Should().Be(2);
        cut.FindAll("tbody tr").Should().HaveCount(1);
    }

    [Fact]
    public async Task Una_fecha_a_medias_no_consulta_avisa_y_no_ofrece_exportar_la_bitacora_entera()
    {
        using var reloj = RelojDePrueba.FijarDia();
        var mediador = Preparar([Ingreso("Ana Pérez", EntradaUtc, null)]);
        var cut = await CargadaAsync();
        var consultas = mediador.Enviadas.OfType<ObtenerBitacoraIngresosQuery>().Count();

        await Cambiar(cut, () => Campo(cut, "Desde").Instance.FechaNoValidaChanged.InvokeAsync(true));

        cut.Find("[data-pieza=error-fecha-incompleta]").TextContent.Should().Contain("Escribe la fecha completa");
        cut.FindAll("tbody tr").Should().BeEmpty();
        cut.FindAll("a[download]").Should().BeEmpty();
        cut.FindComponent<CabeceraListado>().Instance.Menu.Should().BeNull("sin consulta válida tampoco se ofrece el CSV");
        mediador.Enviadas.OfType<ObtenerBitacoraIngresosQuery>().Count().Should().Be(consultas);

        await Cambiar(cut, () => Campo(cut, "Desde").Instance.FechaNoValidaChanged.InvokeAsync(false));

        cut.FindAll("tbody tr").Should().HaveCount(1);
        cut.FindAll("a[download]").Should().HaveCount(1);
    }

    [Fact]
    public async Task Si_la_consulta_falla_enseña_el_error_y_no_una_lista_vacia()
    {
        using var reloj = RelojDePrueba.FijarDia();
        var mediador = Preparar();
        mediador.FallaLaBitacora = true;

        var cut = await CargadaAsync();

        cut.Markup.Should().Contain("La bitácora no está disponible").And.NotContain("Sin registros en estas fechas");
        cut.FindAll("a[download]").Should().BeEmpty("sin tabla no se ofrece un fichero que la pantalla no enseña");
        cut.FindComponent<CabeceraListado>().Instance.Menu.Should().BeNull("tampoco el CSV");

        mediador.FallaLaBitacora = false;
        await cut.FindAll("button").First(b => b.TextContent.Trim() == "Reintentar").ClickAsync(new MouseEventArgs());

        cut.Find("a[download]").GetAttribute("href").Should().StartWith(BitacoraIngresosEndpoints.RutaExcel);
        cut.FindComponent<CabeceraListado>().Instance.Menu.Should().NotBeNull("al volver a cargar, la exportación vuelve");
        Pastilla(cut, "Empresa contratista").Instance.Opciones.Should().NotBeEmpty("al volver a cargar, también vuelven los filtros");
    }

    private MediadorDePrueba PrepararConFalloDeOpciones(IngresoBitacoraDto ingreso)
    {
        var mediador = Preparar([ingreso]);
        mediador.Compuerta = q => q.SoloOpciones
            ? Task.FromException(new InvalidOperationException("sin opciones"))
            : Task.CompletedTask;
        return mediador;
    }

    [Fact]
    public async Task Si_solo_fallan_las_opciones_conserva_los_ingresos_y_ofrece_reintentar()
    {
        using var reloj = RelojDePrueba.FijarDia();
        var ingreso = Ingreso("Ana Pérez", new DateTime(2026, 11, 20, 7, 0, 0, DateTimeKind.Utc), null);
        PrepararConFalloDeOpciones(ingreso);

        var cut = await CargadaAsync();

        cut.Find($"tr[data-ingreso='{ingreso.EntradaId}']").TextContent.Should().Contain("Ana Pérez");
        cut.Markup.Should().NotContain("La bitácora no está disponible");
        Pastilla(cut, "Centro").Instance.Opciones.Should().BeEmpty();
        Pastilla(cut, "Empresa contratista").Instance.Opciones.Should().BeEmpty();
        cut.FindAll("button").Should().ContainSingle(b => b.TextContent.Trim() == "Reintentar",
            "el fallo de las opciones se puede reintentar aunque la tabla haya cargado");
    }

    [Fact]
    public async Task Reintentar_las_opciones_recupera_ambos_selectores_sin_volver_a_pedir_los_ingresos()
    {
        using var reloj = RelojDePrueba.FijarDia();
        var ingreso = Ingreso("Ana Pérez", new DateTime(2026, 11, 20, 7, 0, 0, DateTimeKind.Utc), null);
        var mediador = PrepararConFalloDeOpciones(ingreso);
        var cut = await CargadaAsync();

        mediador.Compuerta = null;
        await cut.FindAll("button").Should().ContainSingle(b => b.TextContent.Trim() == "Reintentar").Which.ClickAsync(new MouseEventArgs());

        Pastilla(cut, "Centro").Instance.Opciones.Select(o => o.Texto).Should().Equal("Nave sur", "Planta Zaragoza Norte");
        Pastilla(cut, "Empresa contratista").Instance.Opciones.Select(o => o.Texto).Should().Equal("Instalaciones del Sur", "Montajes Moncayo S.L.");
        cut.FindAll("button").Should().NotContain(b => b.TextContent.Trim() == "Reintentar");
        cut.Find($"tr[data-ingreso='{ingreso.EntradaId}']").TextContent.Should().Contain("Ana Pérez");
        mediador.Enviadas.OfType<ObtenerBitacoraIngresosQuery>().Select(q => q.SoloOpciones).Should().Equal(true, false, true);
    }

    [Fact]
    public async Task Dos_pulsaciones_de_reintento_con_la_primera_pendiente_solo_consultan_una_vez()
    {
        using var reloj = RelojDePrueba.FijarDia();
        var mediador = PrepararConFalloDeOpciones(Ingreso("Ana Pérez", EntradaUtc, null));
        var cut = await CargadaAsync();
        var reintentar = cut.FindComponents<Boton>().Single(b => b.Markup.Contains("Reintentar")).Instance.OnClick;
        var retenida = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var soltar = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        mediador.Compuerta = q => q.SoloOpciones && retenida.TrySetResult() ? soltar.Task : Task.CompletedTask;

        var primera = cut.InvokeAsync(() => reintentar.InvokeAsync());
        try
        {
            await retenida.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await cut.InvokeAsync(() => reintentar.InvokeAsync());
        }
        finally
        {
            soltar.TrySetResult();
            await primera;
        }

        mediador.Enviadas.OfType<ObtenerBitacoraIngresosQuery>().Select(q => q.SoloOpciones)
            .Should().Equal(true, false, true);
        Pastilla(cut, "Centro").Instance.Opciones.Should().NotBeEmpty();
    }

    // ------------------------------------------------------------ Filtros

    [Fact]
    public async Task Los_filtros_llegan_a_la_consulta_y_vuelven_a_la_primera_pagina()
    {
        using var reloj = RelojDePrueba.FijarDia();
        var mediador = Preparar([Ingreso("Ana Pérez", EntradaUtc, null)], total: 75);
        var cut = await CargadaAsync();
        await Cambiar(cut, () => cut.FindComponent<PaginadorSimple>().Instance.PaginaActualChanged.InvokeAsync(3));
        mediador.UltimaConsulta.Pagina.Should().Be(3);

        await Cambiar(cut, () => Buscador(cut).Instance.ValorChanged.InvokeAsync("ana"));
        await Cambiar(cut, () => Pastilla(cut, "Centro").Instance.ValorChanged.InvokeAsync(CentroId.ToString()));
        await Cambiar(cut, () => Pastilla(cut, "Empresa contratista").Instance.ValorChanged.InvokeAsync(EmpresaId.ToString()));
        await Cambiar(cut, () => Campo(cut, "Desde").Instance.ValorChanged.InvokeAsync("2026-11-01"));
        await Cambiar(cut, () => Campo(cut, "Hasta").Instance.ValorChanged.InvokeAsync("2026-11-20"));

        mediador.UltimaConsulta.Should().Be(new ObtenerBitacoraIngresosQuery(
            CentroId: CentroId, EmpresaContratistaId: EmpresaId, Trabajador: "ana",
            Desde: new DateOnly(2026, 11, 1), Hasta: new DateOnly(2026, 11, 20), Pagina: 1, TamanoPagina: 20, ConRecuentos: true));
        mediador.Enviadas.OfType<ObtenerBitacoraIngresosQuery>().Last(q => q.SoloOpciones).Should()
            .Be(mediador.UltimaConsulta with { SoloOpciones = true, TamanoPagina = 25, ConRecuentos = false });
    }

    [Fact]
    public async Task Las_opciones_de_Centro_y_Empresa_incluyen_ingresos_que_no_estan_en_la_pagina()
    {
        using var reloj = RelojDePrueba.FijarDia();
        var mediador = Preparar([Ingreso("Ana Pérez", EntradaUtc, null)], total: 25);
        var cut = await CargadaAsync();

        Pastilla(cut, "Centro").Instance.Opciones.Select(o => o.Texto).Should().Equal("Nave sur", "Planta Zaragoza Norte");
        Pastilla(cut, "Empresa contratista").Instance.Opciones.Select(o => o.Texto).Should().Equal("Instalaciones del Sur", "Montajes Moncayo S.L.");
        mediador.Enviadas.OfType<ObtenerContratosAccesoQuery>().Should().BeEmpty();
    }

    [Fact]
    public async Task Un_rango_de_mas_de_366_dias_no_consulta_dice_por_que_y_no_ofrece_exportar()
    {
        using var reloj = RelojDePrueba.FijarDia();
        var mediador = Preparar([Ingreso("Ana Pérez", EntradaUtc, null)]);
        var cut = await CargadaAsync();
        var hoy = HastaPorDefecto;
        await Cambiar(cut, () => Campo(cut, "Desde").Instance.ValorChanged.InvokeAsync(BitacoraIngresosUi.Dia(hoy.AddDays(-365))));
        cut.FindAll("[data-pieza=error-rango-amplio]").Should().BeEmpty("366 días, los dos extremos incluidos, sí se admiten");
        var consultas = mediador.Enviadas.OfType<ObtenerBitacoraIngresosQuery>().Count();

        await Cambiar(cut, () => Campo(cut, "Desde").Instance.ValorChanged.InvokeAsync(BitacoraIngresosUi.Dia(hoy.AddDays(-366))));

        cut.Find("[data-pieza=error-rango-amplio]").TextContent.Should().Be("El rango no puede abarcar más de 366 días. Acerca Desde y Hasta.");
        cut.FindAll("tbody tr").Should().BeEmpty();
        cut.FindAll("a[download]").Should().BeEmpty();
        cut.FindComponent<CabeceraListado>().Instance.Menu.Should().BeNull("tampoco se ofrece el CSV");
        mediador.Enviadas.OfType<ObtenerBitacoraIngresosQuery>().Count().Should().Be(consultas);
    }

    [Fact]
    public async Task Un_rango_imposible_no_consulta_dice_por_que_y_no_ofrece_exportar()
    {
        using var reloj = RelojDePrueba.FijarDia();
        var mediador = Preparar([Ingreso("Ana Pérez", EntradaUtc, null)]);
        var cut = await CargadaAsync();
        var consultas = mediador.Enviadas.OfType<ObtenerBitacoraIngresosQuery>().Count();

        await Cambiar(cut, () => Campo(cut, "Desde").Instance.ValorChanged.InvokeAsync(BitacoraIngresosUi.Dia(HastaPorDefecto.AddDays(-10))));
        await Cambiar(cut, () => Campo(cut, "Hasta").Instance.ValorChanged.InvokeAsync(BitacoraIngresosUi.Dia(HastaPorDefecto.AddDays(-20))));

        cut.Find("[data-pieza=error-rango]").TextContent.Should().Contain("Desde no puede ser posterior a Hasta");
        cut.FindAll("tbody tr").Should().BeEmpty();
        cut.FindAll("a[download]").Should().BeEmpty();
        cut.FindComponent<CabeceraListado>().Instance.Menu.Should().BeNull("sin consulta válida tampoco se ofrece el CSV");
        // Solo el primer cambio tiene rango válido, tanto para los selectores como para la tabla.
        var enviadas = mediador.Enviadas.OfType<ObtenerBitacoraIngresosQuery>().Skip(consultas).ToList();
        enviadas.Select(q => q.SoloOpciones).Should().Equal(true, false);
        enviadas.Should().OnlyContain(q => q.Desde == HastaPorDefecto.AddDays(-10) && q.Hasta == HastaPorDefecto);
    }

    [Fact]
    public async Task Quitar_los_filtros_vuelve_a_los_ultimos_30_dias()
    {
        using var reloj = RelojDePrueba.FijarDia();
        var mediador = Preparar([Ingreso("Ana Pérez", EntradaUtc, null)]);
        var cut = await CargadaAsync();
        await Cambiar(cut, () => Buscador(cut).Instance.ValorChanged.InvokeAsync("ana"));
        await Cambiar(cut, () => Campo(cut, "Desde").Instance.ValorChanged.InvokeAsync("2026-11-01"));

        await cut.Find("button.limpiar-filtros-barra").ClickAsync(new MouseEventArgs());

        mediador.UltimaConsulta.Should().Be(new ObtenerBitacoraIngresosQuery(
            Desde: DesdePorDefecto, Hasta: HastaPorDefecto, Pagina: 1, TamanoPagina: 20, ConRecuentos: true));
    }

    [Fact]
    public async Task Quitar_un_chip_quita_solo_su_filtro_y_vuelve_a_la_primera_pagina()
    {
        using var reloj = RelojDePrueba.FijarDia();
        var mediador = Preparar([Ingreso("Ana Pérez", EntradaUtc, null)], total: 75);
        var cut = await CargadaAsync();
        var desde = HastaPorDefecto.AddDays(-55);
        await Cambiar(cut, () => Buscador(cut).Instance.ValorChanged.InvokeAsync("ana"));
        await Cambiar(cut, () => Pastilla(cut, "Centro").Instance.ValorChanged.InvokeAsync(CentroId.ToString()));
        await Cambiar(cut, () => Campo(cut, "Desde").Instance.ValorChanged.InvokeAsync(BitacoraIngresosUi.Dia(desde)));
        await Cambiar(cut, () => cut.FindComponent<PaginadorSimple>().Instance.PaginaActualChanged.InvokeAsync(3));
        var etiquetas = cut.FindComponents<ChipFiltro>().Select(c => c.Instance.Etiqueta ?? string.Empty).ToList();
        etiquetas.Should().HaveCount(3);
        etiquetas.Should().ContainSingle(e => e.Contains("Planta Zaragoza Norte"), "el chip del Centro enseña su nombre, no su identificador");
        etiquetas.Should().ContainSingle(e => e.Contains(BitacoraIngresosUi.DiaLegible(desde)), "el chip de la fecha enseña el día como la columna Fecha");

        var chipCentro = cut.FindComponents<ChipFiltro>().Single(c => (c.Instance.Etiqueta ?? string.Empty).Contains("Planta Zaragoza Norte"));
        await Cambiar(cut, () => chipCentro.Instance.OnQuitar.InvokeAsync());

        mediador.UltimaConsulta.Should().Be(new ObtenerBitacoraIngresosQuery(
            Trabajador: "ana", Desde: desde, Hasta: HastaPorDefecto, Pagina: 1, TamanoPagina: 20, ConRecuentos: true));
        cut.FindComponents<ChipFiltro>().Select(c => c.Instance.Etiqueta ?? string.Empty).Should().HaveCount(2)
            .And.NotContain(e => e.Contains("Planta Zaragoza Norte"));
    }

    // La tabla y la exportación convierten el texto de los filtros con la misma BitacoraIngresosEndpoints.Consulta: el Trabajador
    // con espacios alrededor filtra por el texto recortado en las dos, y uno en blanco no filtra en ninguna.
    [Fact]
    public async Task El_texto_del_Trabajador_se_recorta_igual_en_la_tabla_y_en_la_exportacion()
    {
        using var reloj = RelojDePrueba.FijarDia();
        var mediador = Preparar([Ingreso("Ana Pérez", EntradaUtc, null)]);
        var cut = await CargadaAsync();

        await Cambiar(cut, () => Buscador(cut).Instance.ValorChanged.InvokeAsync("  ana  "));

        mediador.UltimaConsulta.Trabajador.Should().Be("ana", "la tabla filtra por el texto recortado");
        var enlace = cut.Find("a[download]").GetAttribute("href")!;
        ConsultaDelEnlace(enlace).Should().Be(mediador.UltimaConsulta with { Pagina = 1, TamanoPagina = 25, ConRecuentos = false },
            "el fichero filtra por el mismo texto que la tabla");

        await Cambiar(cut, () => Buscador(cut).Instance.ValorChanged.InvokeAsync("   "));

        mediador.UltimaConsulta.Trabajador.Should().BeNull("un texto en blanco no filtra la tabla");
        ConsultaDelEnlace(cut.Find("a[download]").GetAttribute("href")!).Trabajador.Should().BeNull("ni el fichero");
    }

    // Un texto a medias en «Desde» llega a la página como «» con la marca de no válido; «Limpiar todo» repone el rango
    // de partida. Sin recrear el campo, el texto seguiría a la vista mientras la tabla y la exportación van con otra fecha.
    [Fact]
    public async Task Limpiar_todo_repone_tambien_la_fecha_a_medias_que_el_campo_sigue_enseñando()
    {
        using var reloj = RelojDePrueba.FijarDia();
        var mediador = Preparar([Ingreso("Ana Pérez", EntradaUtc, null)]);
        var cut = await CargadaAsync();
        await Cambiar(cut, () => Buscador(cut).Instance.ValorChanged.InvokeAsync("ana"));
        await cut.Find("input[data-campo-fecha]").InputAsync(new ChangeEventArgs { Value = "15/1" });
        await cut.Find("input[data-campo-fecha]").BlurAsync(new FocusEventArgs());
        cut.Find("[data-pieza=error-fecha-incompleta]");
        cut.FindAll("a[download]").Should().BeEmpty();
        // El texto tecleado vive en el navegador, no en el marcado: lo que el campo deja ver de él es su propio aviso.
        cut.FindAll(".campo-mensaje-error").Should().Contain(e => e.TextContent.Contains("dd/mm/aaaa"));

        await cut.Find("button.limpiar-filtros-barra").ClickAsync(new MouseEventArgs());

        mediador.UltimaConsulta.Trabajador.Should().BeNull();
        cut.FindAll("[data-pieza=error-fecha-incompleta]").Should().BeEmpty();
        cut.FindAll(".campo-mensaje-error").Should().BeEmpty("el campo recreado ya no enseña el texto a medias, que es lo que la tabla y la exportación usan");
        cut.Find("a[download]").GetAttribute("href").Should().Contain("desde=" + BitacoraIngresosUi.Dia(DesdePorDefecto));
    }

    // ------------------------------------------------------------ Exportación

    [Fact]
    public async Task El_enlace_de_exportacion_lleva_los_mismos_filtros_que_la_tabla()
    {
        using var reloj = RelojDePrueba.FijarDia();
        var mediador = Preparar([Ingreso("Ana Pérez", EntradaUtc, null)]);
        var cut = await CargadaAsync();
        await Cambiar(cut, () => Buscador(cut).Instance.ValorChanged.InvokeAsync("ana"));
        await Cambiar(cut, () => Pastilla(cut, "Centro").Instance.ValorChanged.InvokeAsync(CentroId.ToString()));
        await Cambiar(cut, () => Pastilla(cut, "Empresa contratista").Instance.ValorChanged.InvokeAsync(EmpresaId.ToString()));
        await Cambiar(cut, () => Campo(cut, "Desde").Instance.ValorChanged.InvokeAsync("2026-11-01"));
        await Cambiar(cut, () => Campo(cut, "Hasta").Instance.ValorChanged.InvokeAsync("2026-11-20"));

        var enlace = cut.Find("a[download]").GetAttribute("href")!;

        enlace.Should().StartWith(BitacoraIngresosEndpoints.RutaExcel + "?");
        // La consulta que el endpoint construye con el enlace es la de la tabla, salvo la paginación y el recuento: mismas filas, mismo
        // total. Pagina = 1 y TamanoPagina = 25 son solo los valores por omisión del record: el endpoint lee todas las
        // filas de una vez, hasta el techo de PaginadorExportacion (BitacoraIngresosEndpointsTests, 1.234 filas).
        ConsultaDelEnlace(enlace).Should().Be(mediador.UltimaConsulta with { Pagina = 1, TamanoPagina = 25, ConRecuentos = false });
    }

    [Fact]
    public async Task Sin_filtros_el_enlace_de_exportacion_lleva_el_rango_de_la_tabla()
    {
        using var reloj = RelojDePrueba.FijarDia();
        Preparar([Ingreso("Ana Pérez", EntradaUtc, null)]);

        var cut = await CargadaAsync();

        ConsultaDelEnlace(cut.Find("a[download]").GetAttribute("href")!).Should().Be(
            new ObtenerBitacoraIngresosQuery(Desde: DesdePorDefecto, Hasta: HastaPorDefecto) { ConRecuentos = false });
    }

    [Fact]
    public async Task El_CSV_del_menu_lleva_los_mismos_filtros_que_el_Excel()
    {
        using var reloj = RelojDePrueba.FijarDia();
        Preparar([Ingreso("Ana Pérez", EntradaUtc, null)]);
        var cut = await CargadaAsync();
        await Cambiar(cut, () => Buscador(cut).Instance.ValorChanged.InvokeAsync("ana"));
        await Cambiar(cut, () => Campo(cut, "Desde").Instance.ValorChanged.InvokeAsync(BitacoraIngresosUi.Dia(HastaPorDefecto.AddDays(-55))));

        await cut.Find("button[aria-haspopup=menu]").ClickAsync(new MouseEventArgs());
        var csv = cut.FindAll("a").Select(a => a.GetAttribute("href")).First(h => h is not null && h.StartsWith(BitacoraIngresosEndpoints.RutaCsv, StringComparison.Ordinal))!;
        var excel = cut.Find("a[download]").GetAttribute("href")!;

        QueryHelpers.ParseQuery(new Uri("http://x" + csv).Query).Should().BeEquivalentTo(QueryHelpers.ParseQuery(new Uri("http://x" + excel).Query));
    }

    private static ObtenerBitacoraIngresosQuery ConsultaDelEnlace(string enlace)
    {
        var criterios = QueryHelpers.ParseQuery(new Uri("http://x" + enlace).Query);
        string? De(string clave) => criterios.TryGetValue(clave, out var v) ? v.ToString() : null;
        return BitacoraIngresosEndpoints.Consulta(De("centro"), De("empresa"), De("trabajador"), De("desde"), De("hasta"));
    }

    // ------------------------------------------------------------ Resumen de permanencia (AF-11b)

    private static ResumenPermanenciaDto Resumen(string nombre, int dias, decimal frecuencia, int horas, int ingresos, int sinSalida) =>
        new(null, nombre, dias, frecuencia, TimeSpan.FromHours(horas), ingresos, sinSalida);

    private MediadorDePrueba PrepararInforme()
    {
        var mediador = Preparar([Ingreso("Ana Pérez", EntradaUtc, null)]);
        mediador.Informe = new InformePermanenciaDto(
            new DateOnly(2026, 11, 2), new DateOnly(2026, 11, 13), 10,
            [Resumen("Ana Pérez", 4, 0.4m, 32, 4, 1), Resumen("Luis Gil", 0, 0m, 0, 0, 2)],
            [Resumen("Montajes Moncayo S.L.", 5, 0.5m, 40, 5, 0)],
            [Resumen("Planta Zaragoza Norte", 6, 0.6m, 48, 6, 0)]);
        return mediador;
    }

    private async Task<IRenderedComponent<BitacoraIngresos>> ResumenConFechasAsync()
    {
        var cut = await CargadaAsync();
        await Cambiar(cut, () => Campo(cut, "Desde").Instance.ValorChanged.InvokeAsync("2026-11-02"));
        await Cambiar(cut, () => Campo(cut, "Hasta").Instance.ValorChanged.InvokeAsync("2026-11-13"));
        await cut.Find("button[data-vista=resumen]").ClickAsync(new MouseEventArgs());
        cut.Find("table[data-tabla=resumen]");
        return cut;
    }

    [Fact]
    public async Task El_resumen_enseña_las_columnas_de_la_maqueta_y_las_cifras_del_informe()
    {
        using var reloj = RelojDePrueba.FijarDia();
        var mediador = PrepararInforme();

        var cut = await ResumenConFechasAsync();

        cut.FindAll("table[data-tabla=resumen] thead th").Select(c => c.TextContent.Trim())
            .Should().Equal("Trabajador", "Días con presencia", "Frecuencia", "Horas totales", "Media por día", "Sin salida");
        var ana = cut.Find("tr[data-resumen='Ana Pérez']").TextContent;
        ana.Should().Contain("4").And.Contain("de 10").And.Contain("40 %").And.Contain("32 h 00").And.Contain("8 h 00").And.Contain("1 entrada");
        var luis = cut.Find("tr[data-resumen='Luis Gil']").TextContent;
        luis.Should().Contain("0 %").And.Contain("—").And.Contain("2 entradas");
        luis.Should().NotContain("0 h", "los «Sin salida» no suman horas: sin ningún ingreso con salida no hay horas ni media");
        cut.Find("[data-pieza=rango-resumen]").TextContent.Should().Contain("02/11/2026").And.Contain("13/11/2026").And.Contain("10");
        mediador.Enviadas.OfType<ObtenerInformePermanenciaQuery>().Last().Should().Be(
            new ObtenerInformePermanenciaQuery(new DateOnly(2026, 11, 2), new DateOnly(2026, 11, 13)));
    }

    [Fact]
    public async Task En_el_resumen_dos_Trabajadores_con_el_mismo_nombre_se_distinguen_por_su_Empresa_contratista_y_su_Centro()
    {
        using var reloj = RelojDePrueba.FijarDia();
        var mediador = PrepararInforme();
        mediador.Informe = mediador.Informe with
        {
            PorTrabajador =
            [
                Resumen("Ana Pérez", 1, 0.1m, 8, 1, 0) with { Procedencia = new(["Montajes Moncayo S.L."], ["Nave norte"]) },
                Resumen("Ana Pérez", 1, 0.1m, 2, 1, 0) with { Procedencia = new(["Otra contratista S.L."], ["Nave norte", "Planta sur"]) },
                Resumen("Luis Gil", 1, 0.1m, 3, 1, 0),
            ],
        };

        var cut = await ResumenConFechasAsync();

        var filas = cut.FindAll("table[data-tabla=resumen] tbody tr");
        filas.Select(f => f.QuerySelector("[data-pieza=procedencia]")?.TextContent).Should().Equal(
            "Montajes Moncayo S.L. · Nave norte", "Otra contratista S.L. · Nave norte, Planta sur", null);
        filas[0].TextContent.Should().Contain("8 h 00");
        filas[1].TextContent.Should().Contain("2 h 00");
    }

    [Fact]
    public async Task El_resumen_admite_un_rango_que_el_listado_rechaza_y_al_volver_al_listado_se_avisa_de_nuevo()
    {
        using var reloj = RelojDePrueba.FijarDia();
        var mediador = PrepararInforme();
        var cut = await CargadaAsync();
        var desde = HastaPorDefecto.AddDays(-400);
        await Cambiar(cut, () => Campo(cut, "Desde").Instance.ValorChanged.InvokeAsync(BitacoraIngresosUi.Dia(desde)));
        cut.Find("[data-pieza=error-rango-amplio]");
        var consultas = mediador.Enviadas.OfType<ObtenerBitacoraIngresosQuery>().Count();

        await cut.Find("button[data-vista=resumen]").ClickAsync(new MouseEventArgs());
        cut.Find("table[data-tabla=resumen]");

        mediador.Enviadas.OfType<ObtenerInformePermanenciaQuery>().Last().Should().Be(new ObtenerInformePermanenciaQuery(desde, HastaPorDefecto));
        cut.FindAll("[data-pieza=error-rango-amplio]").Should().BeEmpty("el informe recorta el rango y lo dice");
        cut.Find("a[download]").GetAttribute("href").Should().StartWith(BitacoraIngresosEndpoints.RutaResumenPdf);

        await cut.Find("button[data-vista=registros]").ClickAsync(new MouseEventArgs());

        cut.Find("[data-pieza=error-rango-amplio]");
        var opciones = mediador.Enviadas.OfType<ObtenerBitacoraIngresosQuery>()
            .Skip(consultas).Should().ContainSingle().Which;
        opciones.SoloOpciones.Should().BeTrue();
        opciones.Desde.Should().Be(HastaPorDefecto.AddDays(-365));
        opciones.Hasta.Should().Be(HastaPorDefecto);
    }

    [Fact]
    public async Task La_agrupacion_por_Empresa_o_por_Centro_cambia_las_filas_sin_volver_a_consultar()
    {
        using var reloj = RelojDePrueba.FijarDia();
        var mediador = PrepararInforme();
        var cut = await ResumenConFechasAsync();
        var consultas = mediador.Enviadas.OfType<ObtenerInformePermanenciaQuery>().Count();

        await cut.Find("button[data-agrupar=empresa]").ClickAsync(new MouseEventArgs());

        cut.FindAll("table[data-tabla=resumen] thead th")[0].TextContent.Trim().Should().Be("Empresa contratista");
        cut.FindAll("tbody tr").Select(f => f.GetAttribute("data-resumen")).Should().Equal("Montajes Moncayo S.L.");

        await cut.Find("button[data-agrupar=centro]").ClickAsync(new MouseEventArgs());

        cut.FindAll("table[data-tabla=resumen] thead th")[0].TextContent.Trim().Should().Be("Centro");
        cut.FindAll("tbody tr").Select(f => f.GetAttribute("data-resumen")).Should().Equal("Planta Zaragoza Norte");
        mediador.Enviadas.OfType<ObtenerInformePermanenciaQuery>().Count().Should().Be(consultas, "el informe ya trae las tres agrupaciones");
    }

    [Fact]
    public async Task El_resumen_se_descarga_en_PDF_con_los_mismos_filtros_y_la_agrupacion_elegida()
    {
        using var reloj = RelojDePrueba.FijarDia();
        var mediador = PrepararInforme();
        var cut = await CargadaAsync();
        await Cambiar(cut, () => Buscador(cut).Instance.ValorChanged.InvokeAsync("ana"));
        await Cambiar(cut, () => Campo(cut, "Desde").Instance.ValorChanged.InvokeAsync("2026-11-02"));
        await Cambiar(cut, () => Campo(cut, "Hasta").Instance.ValorChanged.InvokeAsync("2026-11-13"));
        await cut.Find("button[data-vista=resumen]").ClickAsync(new MouseEventArgs());
        cut.Find("table[data-tabla=resumen]");
        await Cambiar(cut, () => Pastilla(cut, "Centro").Instance.ValorChanged.InvokeAsync(CentroId.ToString()));

        var opciones = mediador.Enviadas.OfType<ObtenerBitacoraIngresosQuery>().Last();
        opciones.SoloOpciones.Should().BeTrue();
        opciones.CentroId.Should().Be(CentroId);
        opciones.Trabajador.Should().BeNull("el resumen no filtra por el Trabajador escrito en Registros");

        await cut.Find("button[data-agrupar=empresa]").ClickAsync(new MouseEventArgs());

        var enlace = cut.Find("a[download]");
        enlace.GetAttribute("aria-label").Should().Be("Descargar resumen en PDF");
        var uri = new Uri("http://x" + enlace.GetAttribute("href"));
        uri.AbsolutePath.Should().Be(BitacoraIngresosEndpoints.RutaResumenPdf);
        var criterios = QueryHelpers.ParseQuery(uri.Query);
        criterios["agrupar"].ToString().Should().Be("empresa");
        criterios["centro"].ToString().Should().Be(CentroId.ToString());
        criterios["desde"].ToString().Should().Be("2026-11-02");
        criterios["hasta"].ToString().Should().Be("2026-11-13");
        criterios.Should().NotContainKey("trabajador", "el informe no filtra por Trabajador aunque el listado tuviera uno escrito");
        cut.FindComponent<CabeceraListado>().Instance.Menu.Should().BeNull("el resumen no ofrece el CSV del listado");
    }

    [Fact]
    public async Task El_resumen_abre_con_el_mismo_rango_que_el_listado()
    {
        using var reloj = RelojDePrueba.FijarDia();
        var mediador = PrepararInforme();
        var cut = await CargadaAsync();

        await cut.Find("button[data-vista=resumen]").ClickAsync(new MouseEventArgs());

        cut.Find("table[data-tabla=resumen]");
        mediador.Enviadas.OfType<ObtenerInformePermanenciaQuery>().Should().ContainSingle()
            .Which.Should().Be(new ObtenerInformePermanenciaQuery(DesdePorDefecto, HastaPorDefecto));
    }

    // La decisión del módulo: la media por día solo existe por Trabajador. En la Empresa contratista y en el Centro el informe
    // trae 40 h en 5 días y 48 h en 6, que dividirían a 8 h: un número que parece una media y suma Trabajadores distintos.
    [Theory]
    [InlineData("trabajador", "Ana Pérez", "8 h 00", false)]
    [InlineData("empresa", "Montajes Moncayo S.L.", "—", true)]
    [InlineData("centro", "Planta Zaragoza Norte", "—", true)]
    public async Task La_media_por_dia_del_resumen_solo_tiene_cifra_por_Trabajador(string agrupar, string fila, string media, bool conNotaDeMedia)
    {
        using var reloj = RelojDePrueba.FijarDia();
        PrepararInforme();
        var cut = await ResumenConFechasAsync();
        await cut.Find($"button[data-agrupar={agrupar}]").ClickAsync(new MouseEventArgs());

        cut.FindAll("table[data-tabla=resumen] thead th")[4].TextContent.Trim().Should().Be("Media por día");
        cut.Find($"tr[data-resumen='{fila}'] td:nth-child(5)").TextContent.Trim().Should().Be(media);
        cut.FindAll("[data-pieza=pie-media]").Should().HaveCount(conNotaDeMedia ? 1 : 0);
    }

    [Fact]
    public async Task Un_resumen_sin_filas_por_un_filtro_de_Centro_ofrece_quitar_solo_ese_filtro_y_conserva_fechas_y_Trabajador()
    {
        using var reloj = RelojDePrueba.FijarDia();
        var mediador = PrepararInforme();
        var cut = await CargadaAsync();
        await Cambiar(cut, () => Buscador(cut).Instance.ValorChanged.InvokeAsync("ana"));
        await Cambiar(cut, () => Campo(cut, "Desde").Instance.ValorChanged.InvokeAsync("2026-11-02"));
        await Cambiar(cut, () => Campo(cut, "Hasta").Instance.ValorChanged.InvokeAsync("2026-11-13"));
        await Cambiar(cut, () => Pastilla(cut, "Centro").Instance.ValorChanged.InvokeAsync(CentroId.ToString()));
        mediador.Informe = InformePermanenciaDto.Vacio(new DateOnly(2026, 11, 2), new DateOnly(2026, 11, 13));

        await cut.Find("button[data-vista=resumen]").ClickAsync(new MouseEventArgs());

        cut.Markup.Should().Contain("Sin resultados").And.Contain("Ningún registro de estas fechas coincide con los filtros. Cambia Desde y Hasta para ver otros días.");
        var quitar = cut.FindAll("button").Where(b => b.TextContent.Trim() == "Quitar los filtros").Should().ContainSingle().Subject;

        await quitar.ClickAsync(new MouseEventArgs());

        mediador.Enviadas.OfType<ObtenerInformePermanenciaQuery>().Last().Should().Be(
            new ObtenerInformePermanenciaQuery(new DateOnly(2026, 11, 2), new DateOnly(2026, 11, 13)), "solo se quitó el Centro");
        Pastilla(cut, "Centro").Instance.Valor.Should().BeEmpty();
        Campo(cut, "Desde").Instance.Valor.Should().Be("2026-11-02");
        Campo(cut, "Hasta").Instance.Valor.Should().Be("2026-11-13");
        await cut.Find("button[data-vista=registros]").ClickAsync(new MouseEventArgs());
        Buscador(cut).Instance.Valor.Should().Be("ana");
    }

    // El Trabajador es del listado: en el resumen no se ve, no lleva chip y «Limpiar todo» no lo borra a escondidas.
    [Fact]
    public async Task En_el_resumen_el_Trabajador_escrito_no_pinta_chip_y_Limpiar_todo_no_lo_borra()
    {
        using var reloj = RelojDePrueba.FijarDia();
        PrepararInforme();
        var cut = await CargadaAsync();
        await Cambiar(cut, () => Buscador(cut).Instance.ValorChanged.InvokeAsync("ana"));
        await Cambiar(cut, () => Campo(cut, "Desde").Instance.ValorChanged.InvokeAsync("2026-11-02"));
        await Cambiar(cut, () => Campo(cut, "Hasta").Instance.ValorChanged.InvokeAsync("2026-11-13"));
        await cut.Find("button[data-vista=resumen]").ClickAsync(new MouseEventArgs());
        cut.Find("table[data-tabla=resumen]");

        cut.FindComponents<ChipFiltro>().Select(c => c.Instance.Etiqueta).Should().NotContain(e => e.Contains("ana"), "el informe no filtra por Trabajador");
        cut.FindComponents<ChipFiltro>().Should().HaveCount(2, "solo las dos fechas");

        await cut.FindAll("button").Single(b => b.TextContent.Trim() == "Limpiar todo").ClickAsync(new MouseEventArgs());
        Campo(cut, "Desde").Instance.Valor.Should().Be(BitacoraIngresosUi.Dia(DesdePorDefecto));
        await cut.Find("button[data-vista=registros]").ClickAsync(new MouseEventArgs());

        Buscador(cut).Instance.Valor.Should().Be("ana");
    }

    [Fact]
    public async Task Un_resumen_sin_filas_sin_filtro_de_Centro_ni_de_Empresa_dice_sin_resultados_y_no_ofrece_quitar_nada()
    {
        using var reloj = RelojDePrueba.FijarDia();
        var mediador = PrepararInforme();
        var cut = await CargadaAsync();
        await Cambiar(cut, () => Campo(cut, "Desde").Instance.ValorChanged.InvokeAsync("2026-11-02"));
        await Cambiar(cut, () => Campo(cut, "Hasta").Instance.ValorChanged.InvokeAsync("2026-11-13"));
        mediador.Informe = InformePermanenciaDto.Vacio(new DateOnly(2026, 11, 2), new DateOnly(2026, 11, 13));

        await cut.Find("button[data-vista=resumen]").ClickAsync(new MouseEventArgs());

        cut.Markup.Should().Contain("Sin resultados").And.Contain("Ningún registro de estas fechas coincide con los filtros. Cambia Desde y Hasta para ver otros días.");
        cut.FindAll("button").Where(b => b.TextContent.Trim() == "Quitar los filtros").Should().BeEmpty("solo las fechas no se quitan: son el rango del informe");
    }

    [Fact]
    public async Task En_el_resumen_el_buscador_de_Trabajador_no_se_pinta_y_al_volver_al_listado_reaparece()
    {
        using var reloj = RelojDePrueba.FijarDia();
        PrepararInforme();
        var cut = await ResumenConFechasAsync();

        cut.FindComponents<CampoTexto>().Should().NotContain(c => c.Instance.Placeholder == "Filtrar por Trabajador");

        await cut.Find("button[data-vista=registros]").ClickAsync(new MouseEventArgs());
        Buscador(cut);
        cut.Find("button[data-vista=registros]").GetAttribute("aria-pressed").Should().Be("true");
    }

    // ------------------------------------------------------------ Autorización

    [Fact]
    public void La_pagina_solo_admite_los_roles_del_listado_y_no_el_de_control_de_acceso_ni_el_de_Cliente()
    {
        var roles = typeof(BitacoraIngresos).GetCustomAttributes(typeof(AuthorizeAttribute), true).Cast<AuthorizeAttribute>()
            .SelectMany(a => (a.Roles ?? string.Empty).Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
            .ToArray();

        roles.Should().BeEquivalentTo(Roles.Administrador, Roles.DireccionCae, Roles.CoordinadorCae, Roles.GestorCae, Roles.Consulta);
        typeof(BitacoraIngresos).GetCustomAttributes<RouteAttribute>(true).Select(r => r.Template).Should().Equal("/inbound/bitacora");
    }

    // La evaluación que hace AuthorizeRouteView al navegar a la página: la política combinada de sus [Authorize], con la ruta como
    // recurso y los dos handlers de papel de Program.cs. Un rol fuera de la lista no la pasa, y Routes.razor lo lleva entonces a
    // «Acceso denegado» sin pintar la página ni consultar nada. Con papel Inbound (Operador CAE externo) la página no se cierra,
    // porque es del espacio de nombres de Inbound; quien decide sigue siendo el rol.
    [Theory]
    [InlineData(Roles.Administrador, PapelActivo.TenantDeOrigen, true)]
    [InlineData(Roles.DireccionCae, PapelActivo.TenantDeOrigen, true)]
    [InlineData(Roles.CoordinadorCae, PapelActivo.TenantDeOrigen, true)]
    [InlineData(Roles.GestorCae, PapelActivo.TenantDeOrigen, true)]
    [InlineData(Roles.Consulta, PapelActivo.TenantDeOrigen, true)]
    [InlineData(Roles.GestorCae, PapelActivo.Inbound, true)]
    [InlineData(Roles.ControlAcceso, PapelActivo.TenantDeOrigen, false)]
    [InlineData(Roles.Cliente, PapelActivo.TenantDeOrigen, false)]
    [InlineData(Roles.ControlAcceso, PapelActivo.Inbound, false)]
    public async Task Al_navegar_la_autorizacion_admite_los_roles_del_listado_y_niega_los_demas(string rol, PapelActivo papel, bool admitido)
    {
        var servicios = new ServiceCollection();
        servicios.AddLogging();
        servicios.AddAuthorizationCore();
        servicios.AddSingleton<ICurrentUserService>(new UsuarioConPapel(rol, papel));
        servicios.AddSingleton<ITenantActual>(new SeleccionEmpresaGestionadaDePrueba());
        servicios.AddSingleton<ITenantSoloInbound>(new NoSoloInbound());
        servicios.AddScoped<ICriterioDeOutbound, CriterioDeOutbound>();
        servicios.AddScoped<IAuthorizationHandler, PaginaDeOutboundPorPapelAuthorizationHandler>();
        servicios.AddScoped<IAuthorizationHandler, NucleoCerradoConPapelInboundAuthorizationHandler>();
        await using var proveedor = servicios.BuildServiceProvider();
        await using var ambito = proveedor.CreateAsyncScope();
        var politica = await AuthorizationPolicy.CombineAsync(
            ambito.ServiceProvider.GetRequiredService<IAuthorizationPolicyProvider>(),
            typeof(BitacoraIngresos).GetCustomAttributes(true).OfType<IAuthorizeData>());
        var usuario = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Role, rol)], "prueba"));

        var resultado = await ambito.ServiceProvider.GetRequiredService<IAuthorizationService>()
            .AuthorizeAsync(usuario, new RouteData(typeof(BitacoraIngresos), new Dictionary<string, object?>()), politica!);

        politica.Should().NotBeNull("la página declara [Authorize]");
        resultado.Succeeded.Should().Be(admitido, $"{rol} con papel {papel}");
    }

    private sealed class UsuarioConPapel(string rol, PapelActivo papel) : ICurrentUserService
    {
        public Task<Guid?> ObtenerUsuarioActualIdAsync() => Task.FromResult<Guid?>(Guid.NewGuid());
        public Task<string?> ObtenerRolEfectivoAsync() => Task.FromResult<string?>(rol);
        public Task<string?> ObtenerRolOrigenAsync() => Task.FromResult<string?>(rol);
        public Task<Guid?> ObtenerTenantOrigenIdAsync() => Task.FromResult<Guid?>(Guid.NewGuid());
        public Task<bool> TieneDobleFactorActivoAsync() => Task.FromResult(true);
        public Task<PapelActivo> ObtenerPapelActivoAsync() => Task.FromResult(papel);
    }

    private sealed class NoSoloInbound : ITenantSoloInbound
    {
        public Task<bool> EsSoloInboundAsync(Guid tenantId, CancellationToken cancellationToken = default) => Task.FromResult(false);
    }
}
