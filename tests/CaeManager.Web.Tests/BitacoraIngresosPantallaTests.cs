using System.Reflection;
using Bunit;
using CaeManager.Application.Centros.Queries.ObtenerCentrosParaSelector;
using CaeManager.Application.Common;
using CaeManager.Application.Empresas.Queries.ObtenerEmpresaPorId;
using CaeManager.Application.Inbound.AccesoFisico.Bitacora;
using CaeManager.Application.Inbound.ContratosAcceso.Queries;
using CaeManager.Application.Inbound.ContratosAcceso.Queries.ObtenerContratosAcceso;
using CaeManager.Application.Tenants.Queries.ObtenerPerfilVocabularioActual;
using CaeManager.Domain.Inbound.ContratosAcceso;
using CaeManager.Domain.Tenants;
using CaeManager.Infrastructure.Identity;
using CaeManager.Web.Components.DesignSystem;
using CaeManager.Web.Features.Inbound.AccesoFisico;
using CaeManager.Web.Features.Inbound.AccesoFisico.Pages;
using CaeManager.Web.Features.Inbound.ContratosAcceso.Servicios;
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
    private static readonly Guid ClienteId = Guid.Parse("dddddddd-0000-0000-0000-000000000001");

    public BitacoraIngresosPantallaTests()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        Services.AddLocalization();
        this.ConRolDeEscritura();
    }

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
                ObtenerBitacoraIngresosQuery q => new BitacoraIngresosDto(
                    new ResultadoPaginado<IngresoBitacoraDto>(Selector?.Invoke(q) ?? Ingresos, Total, q.Pagina, q.TamanoPagina), SinSalida),
                ObtenerContratosAccesoQuery => (object)(IReadOnlyList<ContratoAccesoDto>)[Contrato()],
                ObtenerCentrosParaSelectorQuery => new[] { new CentroSelectorDto(CentroId, "Planta Zaragoza Norte", "Logística Delta Sur S.A.", "Logística Delta Sur S.A.", ClienteId) },
                ObtenerEmpresaPorIdQuery q => new EmpresaDetalleDto(q.Id, "Montajes Moncayo S.L.", "B12345674", DateTime.UtcNow, [], Guid.NewGuid()),
                ObtenerPerfilVocabularioActualQuery => PerfilVocabularioTenant.Consultora,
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

    private static ContratoAccesoDto Contrato() =>
        new(Guid.NewGuid(), ClienteId, CentroId, EmpresaId, new DateOnly(2020, 1, 1), null, null, true, true, null,
            Guid.NewGuid(), EstadoContratoAcceso.Activo, TipoContratoAcceso.Recurrente, PropiaActividadContrato.Si, 1, 10, null, "Cupo acordado");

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
        Services.AddScoped<ResolutorContratosAcceso>();
        Services.AddSingleton<AntiforgeryStateProvider>(new AntiforgeryFalso());
        return mediador;
    }

    private IRenderedComponent<BitacoraIngresos> Cargada()
    {
        var cut = Render<BitacoraIngresos>();
        cut.WaitForState(() => !cut.Markup.Contains("esqueleto-lista"), TimeSpan.FromSeconds(5));
        return cut;
    }

    // El delegado devuelve la carga entera (CambiarFiltroAsync devuelve CargarAsync): al volver, la consulta ya se hizo.
    private static async Task Cambiar(IRenderedComponent<BitacoraIngresos> cut, Func<Task> cambio)
    {
        await cut.InvokeAsync(cambio);
        cut.WaitForState(() => !cut.Markup.Contains("esqueleto-lista"), TimeSpan.FromSeconds(5));
    }

    private static IRenderedComponent<CampoTexto> Buscador(IRenderedComponent<BitacoraIngresos> cut) =>
        cut.FindComponents<CampoTexto>().First(c => c.Instance.Placeholder == "Filtrar por Trabajador");

    private static IRenderedComponent<PastillaFiltro> Pastilla(IRenderedComponent<BitacoraIngresos> cut, string etiqueta) =>
        cut.FindComponents<PastillaFiltro>().First(p => p.Instance.Etiqueta == etiqueta);

    private static IRenderedComponent<CampoTexto> Campo(IRenderedComponent<BitacoraIngresos> cut, string etiqueta) =>
        cut.FindComponents<CampoTexto>().First(c => c.Instance.Etiqueta == etiqueta);

    // ------------------------------------------------------------ Lectura

    [Fact]
    public void Pinta_las_filas_con_las_horas_y_marca_la_entrada_sin_salida()
    {
        // Invierno: la hora peninsular es UTC+1.
        var cerrada = Ingreso("Ana Pérez", new DateTime(2026, 11, 20, 7, 0, 0, DateTimeKind.Utc), new DateTime(2026, 11, 20, 15, 5, 0, DateTimeKind.Utc));
        var abierta = Ingreso("Luis Gil", new DateTime(2026, 11, 20, 9, 30, 0, DateTimeKind.Utc), null, empresa: null);
        Preparar([abierta, cerrada], total: 2, sinSalida: 1);

        var cut = Cargada();

        var filas = cut.FindAll("tbody tr");
        filas.Should().HaveCount(2);
        var cerradaTexto = filas.Single(f => f.GetAttribute("data-ingreso") == cerrada.EntradaId.ToString()).TextContent;
        cerradaTexto.Should().Contain("20/11/2026").And.Contain("08:00").And.Contain("16:05").And.Contain("8 h 05").And.Contain("Ana Pérez");
        cerradaTexto.Should().NotContain("Sin salida");
        var abiertaTexto = filas.Single(f => f.GetAttribute("data-ingreso") == abierta.EntradaId.ToString()).TextContent;
        abiertaTexto.Should().Contain("Sin salida").And.Contain("Luis Gil").And.Contain("Empresa no disponible");
        cut.Find("[data-pieza=resumen-bitacora]").TextContent.Should().Contain("Registros: 2").And.Contain("Entradas sin salida: 1");
    }

    [Fact]
    public void Pide_a_la_consulta_la_primera_pagina_con_recuentos_y_sin_filtros()
    {
        var mediador = Preparar([Ingreso("Ana Pérez", DateTime.UtcNow, null)]);

        Cargada();

        mediador.UltimaConsulta.Should().Be(new ObtenerBitacoraIngresosQuery(Pagina: 1, TamanoPagina: 20, ConRecuentos: true));
    }

    [Fact]
    public void Sin_registros_y_sin_filtros_lo_dice_y_con_filtros_ofrece_quitarlos()
    {
        Preparar();

        var cut = Cargada();

        cut.Markup.Should().Contain("Todavía no hay registros").And.NotContain("Quitar los filtros");
    }

    [Fact]
    public async Task Con_filtros_y_sin_coincidencias_dice_sin_resultados_y_ofrece_quitarlos()
    {
        var mediador = Preparar();
        var cut = Cargada();

        await Cambiar(cut, () => Buscador(cut).Instance.ValorChanged.InvokeAsync("nadie"));

        cut.Markup.Should().Contain("Sin resultados").And.NotContain("Todavía no hay registros");
        cut.FindAll("button").Count(b => b.TextContent.Trim() == "Quitar los filtros").Should().Be(1);
        mediador.UltimaConsulta.Trabajador.Should().Be("nadie");
    }

    [Fact]
    public async Task Una_respuesta_que_llega_tarde_no_pisa_la_del_filtro_actual()
    {
        var suelta = new TaskCompletionSource();
        var mediador = Preparar([Ingreso("Base", DateTime.UtcNow, null)]);
        mediador.Selector = q => [Ingreso(q.Trabajador == "lenta" ? "Fila Lenta" : "Fila Rapida", DateTime.UtcNow, null)];
        mediador.Compuerta = q => q.Trabajador == "lenta" ? suelta.Task : Task.CompletedTask;
        var cut = Cargada();

        var lenta = cut.InvokeAsync(() => Buscador(cut).Instance.ValorChanged.InvokeAsync("lenta"));
        await Cambiar(cut, () => Buscador(cut).Instance.ValorChanged.InvokeAsync("rapida"));
        suelta.SetResult();
        await lenta;

        cut.Markup.Should().Contain("Fila Rapida").And.NotContain("Fila Lenta");
    }

    [Fact]
    public async Task Una_pagina_que_ya_no_existe_vuelve_a_pedir_la_ultima()
    {
        var mediador = Preparar([Ingreso("Ana Pérez", DateTime.UtcNow, null)], total: 30);
        mediador.Selector = q => q.Pagina > 2 ? [] : [Ingreso("Ana Pérez", DateTime.UtcNow, null)];
        var cut = Cargada();

        await Cambiar(cut, () => cut.FindComponent<PaginadorSimple>().Instance.PaginaActualChanged.InvokeAsync(4));

        mediador.UltimaConsulta.Pagina.Should().Be(2);
        cut.FindAll("tbody tr").Should().HaveCount(1);
    }

    [Fact]
    public async Task Una_fecha_a_medias_no_consulta_avisa_y_no_ofrece_exportar_la_bitacora_entera()
    {
        var mediador = Preparar([Ingreso("Ana Pérez", DateTime.UtcNow, null)]);
        var cut = Cargada();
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
    public void Si_la_consulta_falla_enseña_el_error_y_no_una_lista_vacia()
    {
        var mediador = Preparar();
        mediador.FallaLaBitacora = true;

        var cut = Cargada();

        cut.Markup.Should().Contain("La bitácora no está disponible").And.NotContain("Todavía no hay registros");
        cut.FindAll("button").Should().Contain(b => b.TextContent.Trim() == "Volver a cargar");
    }

    // ------------------------------------------------------------ Filtros

    [Fact]
    public async Task Los_filtros_llegan_a_la_consulta_y_vuelven_a_la_primera_pagina()
    {
        var mediador = Preparar([Ingreso("Ana Pérez", DateTime.UtcNow, null)], total: 75);
        var cut = Cargada();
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
    }

    [Fact]
    public void Las_opciones_de_Centro_y_Empresa_salen_de_los_contratos_de_acceso_visibles()
    {
        Preparar([Ingreso("Ana Pérez", DateTime.UtcNow, null)]);
        var cut = Cargada();

        Pastilla(cut, "Centro").Instance.Opciones.Select(o => o.Texto).Should().Equal("Planta Zaragoza Norte");
        Pastilla(cut, "Empresa contratista").Instance.Opciones.Select(o => o.Texto).Should().Equal("Montajes Moncayo S.L.");
    }

    [Fact]
    public async Task Un_rango_imposible_no_consulta_dice_por_que_y_no_ofrece_exportar()
    {
        var mediador = Preparar([Ingreso("Ana Pérez", DateTime.UtcNow, null)]);
        var cut = Cargada();
        var consultas = mediador.Enviadas.OfType<ObtenerBitacoraIngresosQuery>().Count();

        await Cambiar(cut, () => Campo(cut, "Desde").Instance.ValorChanged.InvokeAsync("2026-11-20"));
        await Cambiar(cut, () => Campo(cut, "Hasta").Instance.ValorChanged.InvokeAsync("2026-11-01"));

        cut.Find("[data-pieza=error-rango]").TextContent.Should().Contain("Desde no puede ser posterior a Hasta");
        cut.FindAll("tbody tr").Should().BeEmpty();
        cut.FindAll("a[download]").Should().BeEmpty();
        cut.FindComponent<CabeceraListado>().Instance.Menu.Should().BeNull("sin consulta válida tampoco se ofrece el CSV");
        // La consulta de «Desde» sola sí se hizo; la del rango imposible no.
        mediador.Enviadas.OfType<ObtenerBitacoraIngresosQuery>().Count().Should().Be(consultas + 1);
    }

    [Fact]
    public async Task Quitar_los_filtros_vuelve_a_la_consulta_sin_criterios()
    {
        var mediador = Preparar([Ingreso("Ana Pérez", DateTime.UtcNow, null)]);
        var cut = Cargada();
        await Cambiar(cut, () => Buscador(cut).Instance.ValorChanged.InvokeAsync("ana"));

        cut.Find("button.limpiar-filtros-barra").Click();

        cut.WaitForAssertion(() => mediador.UltimaConsulta.Trabajador.Should().BeNull(), TimeSpan.FromSeconds(5));
    }

    // Un texto a medias en «Desde» llega a la página como «» con la marca de no válido; «Limpiar todo» deja ambas en su valor
    // vacío. Sin recrear el campo, el texto seguiría a la vista mientras la tabla y la exportación van sin fecha.
    [Fact]
    public async Task Limpiar_todo_vacia_tambien_la_fecha_a_medias_que_el_campo_sigue_enseñando()
    {
        var mediador = Preparar([Ingreso("Ana Pérez", DateTime.UtcNow, null)]);
        var cut = Cargada();
        await Cambiar(cut, () => Buscador(cut).Instance.ValorChanged.InvokeAsync("ana"));
        await cut.Find("input[data-campo-fecha]").InputAsync(new ChangeEventArgs { Value = "15/1" });
        await cut.Find("input[data-campo-fecha]").BlurAsync(new FocusEventArgs());
        cut.WaitForAssertion(() => cut.Find("[data-pieza=error-fecha-incompleta]"), TimeSpan.FromSeconds(5));
        cut.FindAll("a[download]").Should().BeEmpty();
        // El texto tecleado vive en el navegador, no en el marcado: lo que el campo deja ver de él es su propio aviso.
        cut.FindAll(".campo-mensaje-error").Should().Contain(e => e.TextContent.Contains("dd/mm/aaaa"));

        cut.Find("button.limpiar-filtros-barra").Click();

        cut.WaitForAssertion(() => mediador.UltimaConsulta.Trabajador.Should().BeNull(), TimeSpan.FromSeconds(5));
        cut.WaitForAssertion(() => cut.FindAll("[data-pieza=error-fecha-incompleta]").Should().BeEmpty(), TimeSpan.FromSeconds(5));
        cut.FindAll(".campo-mensaje-error").Should().BeEmpty("el campo recreado ya no enseña el texto a medias, que es lo que la tabla y la exportación usan");
        cut.WaitForAssertion(() => cut.Find("a[download]").GetAttribute("href").Should().NotContain("desde="), TimeSpan.FromSeconds(5));
    }

    // ------------------------------------------------------------ Exportación

    [Fact]
    public async Task El_enlace_de_exportacion_lleva_los_mismos_filtros_que_la_tabla()
    {
        var mediador = Preparar([Ingreso("Ana Pérez", DateTime.UtcNow, null)]);
        var cut = Cargada();
        await Cambiar(cut, () => Buscador(cut).Instance.ValorChanged.InvokeAsync("ana"));
        await Cambiar(cut, () => Pastilla(cut, "Centro").Instance.ValorChanged.InvokeAsync(CentroId.ToString()));
        await Cambiar(cut, () => Pastilla(cut, "Empresa contratista").Instance.ValorChanged.InvokeAsync(EmpresaId.ToString()));
        await Cambiar(cut, () => Campo(cut, "Desde").Instance.ValorChanged.InvokeAsync("2026-11-01"));
        await Cambiar(cut, () => Campo(cut, "Hasta").Instance.ValorChanged.InvokeAsync("2026-11-20"));

        var enlace = cut.Find("a[download]").GetAttribute("href")!;

        enlace.Should().StartWith(BitacoraIngresosEndpoints.RutaExcel + "?");
        // La consulta que el endpoint construye con el enlace es la de la tabla, salvo la paginación y el recuento: mismas filas, mismo total.
        ConsultaDelEnlace(enlace).Should().Be(mediador.UltimaConsulta with { Pagina = 1, TamanoPagina = 25, ConRecuentos = false });
    }

    [Fact]
    public void Sin_filtros_el_enlace_de_exportacion_no_lleva_criterios()
    {
        Preparar([Ingreso("Ana Pérez", DateTime.UtcNow, null)]);

        var cut = Cargada();

        cut.Find("a[download]").GetAttribute("href").Should().Be(BitacoraIngresosEndpoints.RutaExcel);
    }

    [Fact]
    public async Task El_CSV_del_menu_lleva_los_mismos_filtros_que_el_Excel()
    {
        Preparar([Ingreso("Ana Pérez", DateTime.UtcNow, null)]);
        var cut = Cargada();
        await Cambiar(cut, () => Buscador(cut).Instance.ValorChanged.InvokeAsync("ana"));
        await Cambiar(cut, () => Campo(cut, "Desde").Instance.ValorChanged.InvokeAsync("2026-11-01"));

        cut.Find("button[aria-haspopup=menu]").Click();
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
}
