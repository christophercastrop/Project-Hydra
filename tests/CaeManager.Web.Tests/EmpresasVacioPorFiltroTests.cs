using CaeManager.Domain.Common;
using CaeManager.Application.Operaciones.IncorporacionCartera.Queries;
using Bunit;
using CaeManager.Application.Common;
using CaeManager.Application.Empresas.Commands.CrearEmpresa;
using CaeManager.Application.Empresas.Queries.ObtenerEmpresas;
using CaeManager.Application.Tenants.Queries.ObtenerClientesAutorizados;
using CaeManager.Application.Tenants.Queries.ObtenerPerfilVocabularioActual;
using CaeManager.Application.Tenants.Queries.UsaRotulosPrimeraPersona;
using CaeManager.Application.Usuarios.Queries.ObtenerPersonasConCartera;
using CaeManager.Domain.Tenants;
using CaeManager.Web.Components.DesignSystem;
using CaeManager.Web.Components.Workspace;
using CaeManager.Web.Features.Empresas.Pages;
using FluentAssertions;
using FluentValidation;
using MediatR;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Doble = CaeManager.Web.Tests.LecturasTrasUnCambioDeOtroCircuitoTests.Doble;

namespace CaeManager.Web.Tests;

/// <summary>
/// La lista de Empresas tiene que distinguir <b>«aún no hay empresas»</b> de
/// <b>«ninguna coincide con el filtro»</b>: son dos situaciones distintas y
/// llevan a acciones opuestas. Ofrecer «crea la primera» a quien acaba de
/// teclear mal una razón social es mandarlo a duplicar una que ya existe.
///
/// <para>
/// Hasta 2026-09-07 se pintaba el mismo <c>EstadoVacio</c> en los dos casos —
/// el propio mockup «Empresas TALVEG.dc.html» lo marcaba como HUECO EN EL
/// CÓDIGO. Es el mismo defecto que <see cref="UsuariosBusquedaTests"/> ya
/// cierra para Usuarios, con una diferencia importante: allí el filtrado es en
/// memoria y aquí es de servidor, así que la copia NO puede afirmar que existan
/// empresas dadas de alta — la consulta solo devuelve el total ya filtrado.
/// </para>
/// </summary>
public class EmpresasVacioPorFiltroTests : BunitContext
{
    /// <summary>
    /// La página monta AtajosListaTeclado, que importa ./js/atajos-lista.js.
    /// Ese módulo queda fuera de lo que este test observa — mismo criterio que
    /// <see cref="AtajosGlobalesTests"/>.
    /// </summary>
    public EmpresasVacioPorFiltroTests()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        this.ConRolDeEscritura();
    }

    /// <summary>La página lanza dos consultas por el mismo IMediator: el perfil de vocabulario y la lista.</summary>
    private sealed class MediatorPorTipo : IMediator
    {
        public bool AlcanceCero { get; init; }

        public required IReadOnlyList<EmpresaListaDto> Empresas { get; init; }

        public Task<TResponse> Send<TResponse>(IRequest<TResponse> request, CancellationToken cancellationToken = default) =>
            Task.FromResult((TResponse)(object)(request switch
            {
                ObtenerPerfilVocabularioActualQuery => PerfilVocabularioTenant.Consultora,
                UsaRotulosPrimeraPersonaQuery => false,
                ObtenerClientesAutorizadosQuery => (object)(IReadOnlyList<ClienteAutorizadoDto>)[new(Guid.NewGuid(), "Propia", EsOrigen: true)],
                ObtenerEmpresasQuery q => (object)new ResultadoPaginado<EmpresaListaDto>(
                    Empresas, Empresas.Count, q.Pagina, q.TamanoPagina),
                ObtenerAlcanceCeroQuery => (object)AlcanceCero,
                ObtenerCandidatosIncorporacionCarteraQuery => Result.Exito<IReadOnlyList<CandidatoIncorporacionCarteraDto>>([]),
                ObtenerPersonasConCarteraQuery => (IReadOnlyList<CarterasDeOperacion>)[],
                CaeManager.Application.Usuarios.Queries.ObtenerOperadoresCaeDeMiTenant.ObtenerOperadoresCaeDeMiTenantQuery => (IReadOnlyList<CarterasDeOperacion>)[],
                _ => throw new NotSupportedException($"Consulta no prevista en este test: {request.GetType().Name}.")
            }));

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

    private sealed class UsuarioActualFalso : ICurrentUserService
    {
        public Task<Guid?> ObtenerUsuarioActualIdAsync() => Task.FromResult<Guid?>(Guid.NewGuid());
        public Task<string?> ObtenerRolOrigenAsync() => ObtenerRolEfectivoAsync();
        public Task<string?> ObtenerRolEfectivoAsync() => Task.FromResult<string?>("Administrador");
        public Task<Guid?> ObtenerTenantOrigenIdAsync() => Task.FromResult<Guid?>(Guid.NewGuid());
        public Task<bool> TieneDobleFactorActivoAsync() => Task.FromResult(true);
    }

    /// <param name="busqueda">Valor del filtro de texto que llega por la URL (?q=).</param>
    /// <param name="estado">Valor del filtro documental que llega por la URL (?estado=).</param>
    private IRenderedComponent<Empresas> Renderizar(string? busqueda = null, string? estado = null,
        params EmpresaListaDto[] empresas)
    {
        Services.AddScoped<IMediator>(_ => new MediatorPorTipo { Empresas = empresas, AlcanceCero = _alcanceCero });
        Services.AddScoped<ToastService>();
        Services.AddScoped<ITenantActual>(_ => new SeleccionEmpresaGestionadaDePrueba());
        // Empresas pinta con IStringLocalizer<TextosEmpresas> (la «Vista rápida» del menú de fila).
        Services.AddLocalization();
        Services.AddScoped<ContextWorkspaceService>();
        Services.AddScoped<ICurrentUserService, UsuarioActualFalso>();
        Services.AddSingleton(Doble.De<CaeManager.Application.Common.ICriterioDeOutbound>(false));
        Services.AddScoped<IValidator<CrearEmpresaCommand>>(_ => new InlineValidator<CrearEmpresaCommand>());

        // Los filtros son [SupplyParameterFromQuery]: no se pasan como
        // parámetros de componente —Blazor lo rechaza explícitamente— sino
        // navegando a la URI que los lleva, igual que en el producto.
        var partes = new List<string>();
        if (!string.IsNullOrWhiteSpace(busqueda)) partes.Add("q=" + Uri.EscapeDataString(busqueda));
        if (!string.IsNullOrWhiteSpace(estado)) partes.Add("estado=" + Uri.EscapeDataString(estado));
        var nav = Services.GetRequiredService<NavigationManager>();
        nav.NavigateTo(partes.Count == 0 ? "empresas" : "empresas?" + string.Join('&', partes));

        return Render<Empresas>();
    }

    [Fact]
    public void Sin_resultados_y_con_busqueda_no_invita_a_crear_la_primera_empresa()
    {
        var cut = Renderizar(busqueda: "Refrielectric");

        cut.Markup.Should().Contain("Ningún resultado con estos filtros");
        cut.Markup.Should().Contain("Quitar filtros");
        cut.Markup.Should().NotContain("Todavía no hay empresas",
            "decir «crea la primera» a quien busca algo que no aparece lo manda a duplicar una empresa existente");
    }

    [Fact]
    public void Sin_resultados_y_con_filtro_documental_tambien_lo_distingue()
    {
        var cut = Renderizar(estado: nameof(CaeManager.Domain.Documentos.EstadoDocumento.Vencido));

        cut.Markup.Should().Contain("Ningún resultado con estos filtros");
        cut.Markup.Should().NotContain("Todavía no hay empresas");
    }

    [Fact]
    public void La_copia_no_afirma_que_existan_empresas_dadas_de_alta()
    {
        var cut = Renderizar(busqueda: "Refrielectric");

        // Anclar primero que el estado SÍ se ha pintado. Sin esta línea el test
        // pasa aunque la rama no se active nunca —una aserción de ausencia sin
        // barrera es verde vacío—, y se descubrió justo así: al anular la rama
        // por mutación, este test siguió en verde cuando debía caer.
        cut.Markup.Should().Contain("Ningún resultado con estos filtros");

        // El filtrado es de servidor: la consulta devuelve el total YA filtrado,
        // así que la pantalla no sabe cuántas empresas hay sin filtro. Afirmarlo
        // sería mentir con cero empresas y un filtro escrito.
        cut.Markup.Should().NotContain("Hay empresas dadas de alta");
    }

    [Fact]
    public void Sin_filtros_y_sin_registros_sigue_invitando_a_crear_la_primera()
    {
        var cut = Renderizar();

        cut.Markup.Should().Contain("Todavía no hay empresas");
        cut.Markup.Should().Contain("Da de alta la primera o impórtalas desde una hoja de cálculo.");
        cut.Markup.Should().NotContain("Ningún resultado con estos filtros");
    }

    /// <summary>
    /// Con la lista vacía por filtro, los dos filtros puestos siguen a la vista: la búsqueda como chip con su
    /// valor y el estado documental marcado en la franja, con el rótulo del catálogo («Vencidos») y no el valor
    /// crudo del enum.
    /// </summary>
    [Fact]
    public void Los_filtros_activos_se_ven_la_busqueda_como_chip_con_su_valor_y_el_estado_marcado_en_la_franja()
    {
        var cut = Renderizar(busqueda: "Refrielectric",
            estado: nameof(CaeManager.Domain.Documentos.EstadoDocumento.Vencido));

        cut.FindAll(".chip-filtro").Select(c => c.TextContent.Trim())
            .Should().ContainSingle("el estado documental ya no tiene chip").Which.Should().Contain("Refrielectric");
        cut.MarcadosEnFranja().Should().Equal(["Vencidos"], "el estado de la URL se ve marcado, con el rótulo del catálogo");
    }

    /// <summary>
    /// La cabecera y la fila tienen que llevar el MISMO número de celdas, o la
    /// rejilla se desalinea en cuanto una fila no pinta alguna. Es justo lo que
    /// pasaba con las detecciones: eran un badge condicional.
    /// </summary>
    [Fact]
    public void La_cabecera_de_columnas_y_la_fila_tienen_el_mismo_numero_de_celdas()
    {
        var cut = Renderizar(empresas: new EmpresaListaDto(Guid.NewGuid(), "Montajes Ebro S.L.", "B-48.220.917", DateTime.UtcNow));

        var cabecera = cut.Find(".cabecera-columnas-empresas");
        // «Empresa» lleva razón social y CIF en una celda de dos líneas (maqueta aprobada): no hay columna CIF.
        // Tampoco «Presta servicio a» (decisión del propietario, 2026-10-08): los Clientes empresariales solo
        // se ven en la fila desplegada.
        // Orden de la maqueta aprobada de listados (cierre I): las detecciones antes que el cumplimiento, y el
        // estado, rotulado «Estado documental», al final.
        cabecera.Children.Select(c => c.TextContent.Trim()).Should().Equal(
            [string.Empty, "Empresa", "Detecciones", "Cumplimiento de sus Trabajadores", "Estado documental", string.Empty],
            "chevron · Empresa · Detecciones · Cumplimiento de sus Trabajadores · Estado documental · acciones");

        var fila = cut.Find(".tarjeta-fila-acordeon-cabecera");
        fila.QuerySelector(".celda-identidad-empresa")!.TextContent.Should().Contain("Montajes Ebro S.L.").And.Contain("B-48.220.917",
            "el CIF sigue en la fila, debajo de la razón social");
        fila.Children.Length.Should().Be(cabecera.Children.Length,
            "cabecera y fila comparten la misma definición de rejilla: si no coinciden las celdas, las columnas no cuadran");
    }

    [Theory]
    [InlineData(null, "")]
    [InlineData(0, "—")]
    public void La_celda_de_detecciones_distingue_fuera_del_ambito_de_gestion_de_cero(int? detecciones, string texto)
    {
        var cut = Renderizar(empresas: new EmpresaListaDto(Guid.NewGuid(), "Montajes Ebro S.L.", "B-48.220.917", DateTime.UtcNow,
            DeteccionesPendientes: detecciones));

        cut.Find(".celda-detecciones-empresa").TextContent.Trim().Should().Be(texto);
        cut.FindAll(".badge-deteccion").Should().BeEmpty();
    }

    /// <summary>
    /// «Detección de trabajadores» solo se ofrece cuando hay alguna pendiente, y desde la
    /// pastilla de la columna Detecciones: la fila no lleva menú «⋯» (patrón de listados,
    /// 2026-10-08). Ofrecerla siempre sería un cambio de producto que nadie ha decidido.
    /// </summary>
    [Fact]
    public void Sin_detecciones_pendientes_la_fila_no_ofrece_la_deteccion()
    {
        var cut = Renderizar(empresas: new EmpresaListaDto(
            Guid.NewGuid(), "Montajes Ebro S.L.", "B-48.220.917", DateTime.UtcNow, null, null, 0));

        cut.FindAll(".lista-filas-acordeon a.boton-360-pagina").Should().ContainSingle(
            "la fila pintada es la barrera que hace válida la comprobación siguiente");
        cut.FindAll(".badge-deteccion").Should().BeEmpty();
        cut.FindAll(".lista-filas-acordeon .menu-acciones-disparador").Should().BeEmpty("la fila no lleva menú «⋯»");
    }

    [Fact]
    public async Task Con_detecciones_pendientes_la_pastilla_lleva_a_la_deteccion()
    {
        var id = Guid.NewGuid();
        var cut = Renderizar(empresas: new EmpresaListaDto(
            id, "Aislamientos Nervión S.L.", "B-48.111.222", DateTime.UtcNow, null, null, 3));

        var pastilla = cut.Find(".lista-filas-acordeon button.badge-deteccion");
        pastilla.TextContent.Should().Contain("3 altas/bajas ›");

        await pastilla.ClickAsync(new MouseEventArgs());

        new Uri(Services.GetRequiredService<NavigationManager>().Uri).AbsolutePath
            .Should().Be($"/empresas/{id}/deteccion-trabajadores");
    }

    [Fact]
    public void Sin_filtros_no_se_pinta_ningun_chip()
    {
        var cut = Renderizar(empresas: new EmpresaListaDto(Guid.NewGuid(), "Montajes Ebro S.L.", "B-48.220.917", DateTime.UtcNow));

        cut.FindAll(".chip-filtro").Should().BeEmpty();
        cut.FindAll(".chips-filtros").Should().BeEmpty(
            "la barra de chips entera sobra cuando no hay nada que quitar");
    }

    // P0-9a (FS-03 a FS-06): con alcance cero —sin ninguna Asignación de Cartera
    // vigente en este Tenant— el vacío no es «Todavía no hay empresas»: la pantalla dice que
    // falta la Asignación de Cartera y a quién pedirla.
    private bool _alcanceCero;

    [Fact]
    public void Con_alcance_cero_y_sin_registros_dice_que_falta_la_Asignacion_de_Cartera()
    {
        _alcanceCero = true;

        var cut = Renderizar();

        cut.Find("[data-estado=sin-asignacion-cartera]").TextContent
            .Should().Contain("No tienes empresas asignadas").And.Contain("Coordinador CAE");
        cut.Markup.Should().NotContain("Todavía no hay empresas");
        cut.Markup.Should().NotContain("+ Nueva empresa", "invitar a crear con alcance cero termina en un duplicado");
    }

    [Fact]
    public void Con_alcance_y_sin_registros_el_vacio_no_cambia()
    {
        _alcanceCero = false;

        var cut = Renderizar();

        cut.Markup.Should().Contain("Todavía no hay empresas");
        cut.Markup.Should().Contain("+ Nueva empresa");
        cut.FindAll("[data-estado=sin-asignacion-cartera]").Should().BeEmpty();
    }
}
