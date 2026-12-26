using CaeManager.Domain.Common;
using CaeManager.Application.Operaciones.IncorporacionCartera.Queries;
using Bunit;
using CaeManager.Application.Alertas.Queries.ObtenerAlertas;
using CaeManager.Application.Alertas.Queries.ObtenerSugerenciasPreventivas;
using CaeManager.Domain.Documentos;
using CaeManager.Web.Components.DesignSystem;
using FluentAssertions;
using MediatR;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;

namespace CaeManager.Web.Tests;

/// <summary>
/// Alertas es <b>la única</b> de las nueve listas del defecto sistémico que
/// filtra <b>en memoria</b>: <c>ObtenerAlertasQuery</c> no acepta filtros,
/// <c>_alertas</c> trae todo y <c>AlertasFiltradas</c> recorta encima. De ahí
/// dos cosas que no valen para ninguna de las otras ocho:
///
/// <list type="bullet">
/// <item>esta pantalla <b>sí sabe</b> cuántas alertas quedan fuera del filtro,
/// así que su copia puede decir un número sin mentir — donde el filtrado es de
/// servidor, afirmarlo sería inventar;</item>
/// <item>y el recuento es exacto por construcción: si ninguna coincide con el
/// estado elegido, todas las que hay están en otros estados.</item>
/// </list>
///
/// <para>
/// Sin la rama, filtrar por «Próximo» y no encontrar nada decía <i>«Nada que
/// reclamar — todos los documentos están vigentes o fuera del umbral de
/// aviso»</i>, que puede ser justo lo contrario de lo que pasa: puede haber una
/// docena vencidos a la vista, en la misma pantalla, un clic más allá.
/// </para>
/// </summary>
public class AlertasVacioPorFiltroTests : BunitContext
{
    /// <summary>La columna Vencimiento usa TextoFechaCopiable, que importa clipboard.js al pintarse; el JavaScript queda fuera.</summary>
    public AlertasVacioPorFiltroTests()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        Services.AddLocalization();
    }

    private sealed class MediatorConAlertas(IReadOnlyList<AlertaDto> alertas) : IMediator
    {
        public bool AlcanceCero { get; init; }

        public Task<TResponse> Send<TResponse>(IRequest<TResponse> request, CancellationToken cancellationToken = default) =>
            Task.FromResult((TResponse)(object)(request switch
            {
                ObtenerAlertasQuery => alertas,
                ObtenerSugerenciasPreventivasQuery => (object)(IReadOnlyList<SugerenciaPreventivaDto>)[],
                ObtenerAlcanceCeroQuery => (object)AlcanceCero,
                ObtenerCandidatosIncorporacionCarteraQuery => Result.Exito<IReadOnlyList<CandidatoIncorporacionCarteraDto>>([]),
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

    private static AlertaDto Alerta(EstadoDocumento estado) => new(
        Guid.NewGuid(), Guid.NewGuid(), "Juan Pérez", Guid.NewGuid(), "Reconocimiento médico",
        new DateOnly(2026, 10, 1), estado, ArchivoUrl: null, CentroNombre: "Centro Zorrotzaurre");

    /// <param name="estado">Valor del filtro que llega por la URL (?Estado=).</param>
    private async Task<IRenderedComponent<Features.Alertas.Pages.Alertas>> RenderizarAsync(
        string? estado = null, params AlertaDto[] alertas)
    {
        Services.AddScoped<IMediator>(_ => new MediatorConAlertas(alertas) { AlcanceCero = _alcanceCero });
        Services.AddScoped<ToastService>();

        // [SupplyParameterFromQuery]: se navega a la URI, no se pasa como parámetro.
        Services.GetRequiredService<NavigationManager>()
            .NavigateTo(estado is null ? "alertas" : "alertas?Estado=" + Uri.EscapeDataString(estado));

        var cut = Render<Features.Alertas.Pages.Alertas>();
        await AbrirGruposAsync(cut);
        return cut;
    }

    /// <summary>Los bloques llegan plegados: se despliegan para leer sus filas.</summary>
    private static async Task AbrirGruposAsync(IRenderedComponent<Features.Alertas.Pages.Alertas> cut)
    {
        // Cada pulsación repinta: se vuelve a buscar la cabecera en vez de reutilizar elementos viejos.
        for (var i = 0; i < cut.FindAll(".alertas-grupo-cabecera").Count; i++)
            await cut.FindAll(".alertas-grupo-cabecera")[i].ClickAsync();
    }

    [Fact]
    public async Task La_alerta_de_Empresa_muestra_su_sujeto_y_abre_el_documento()
    {
        var documentoId = Guid.NewGuid();
        var alerta = new AlertaDto(documentoId, null, "Empresa Norte", Guid.NewGuid(), "Seguro",
            DateOnly.FromDateTime(DateTime.Today).AddDays(-1), EstadoDocumento.Vencido, null, null,
            EmpresaId: Guid.NewGuid(), EmpresaNombre: "Empresa Norte");
        var cut = await RenderizarAsync(null, alerta);

        cut.Find(".tabla-datos").TextContent.Should().Contain("Empresa Norte").And.Contain("Trabajador / Empresa");
        await cut.FindAll("button").Single(b => b.TextContent.Trim() == "Gestionar").ClickAsync();

        Services.GetRequiredService<NavigationManager>().Uri.Should().Contain($"documentoId={documentoId}");
    }

    [Fact]
    public async Task Con_vencidos_a_la_vista_filtrar_por_proximo_no_dice_que_todo_esta_vigente()
    {
        var cut = await RenderizarAsync(estado: nameof(EstadoDocumento.Proximo),
            Alerta(EstadoDocumento.Vencido), Alerta(EstadoDocumento.Vencido));

        cut.Markup.Should().Contain("Ninguna alerta con este estado");
        cut.Markup.Should().Contain("Quitar el filtro");
        cut.Markup.Should().NotContain("Todo lo que piden tus Centros está en regla",
            "hay dos vencidos: decir que todo está vigente es exactamente lo contrario de la verdad");
        cut.Markup.Should().NotContain("Sin alertas",
            "hay dos vencidos: el vacío general no puede aparecer con el filtro puesto");
    }

    /// <summary>
    /// El número no es adorno: es lo que distingue a esta pantalla de las otras
    /// ocho. Como filtra en memoria, puede afirmarlo — y tiene que ser el total
    /// real, no una aproximación.
    /// </summary>
    [Fact]
    public async Task La_copia_dice_cuantas_hay_en_otros_estados_porque_aqui_si_se_sabe()
    {
        var cut = await RenderizarAsync(estado: nameof(EstadoDocumento.Proximo),
            Alerta(EstadoDocumento.Vencido), Alerta(EstadoDocumento.Faltante), Alerta(EstadoDocumento.Urgente));

        cut.Markup.Should().Contain("Ninguna alerta con este estado", "es la barrera de este caso");
        cut.Markup.Should().Contain("Hay 3 documento(s) que reclamar en otros estados.");
    }

    [Fact]
    public async Task Sin_ninguna_alerta_y_con_filtro_puesto_no_se_promete_un_recuento_de_cero()
    {
        var cut = await RenderizarAsync(estado: nameof(EstadoDocumento.Proximo));

        // Sin ninguna alerta en absoluto, "sin alertas" es cierto y es
        // además la buena noticia que el usuario quiere leer. Decir "ninguna
        // con este estado, hay 0 en otros" sería técnicamente cierto y
        // completamente inútil.
        cut.Markup.Should().Contain("Sin alertas");
        cut.Markup.Should().NotContain("Ninguna alerta con este estado");
        cut.Markup.Should().NotContain("Hay 0 documento(s)");
    }

    [Fact]
    public async Task Sin_filtro_y_sin_alertas_sigue_dando_la_buena_noticia()
    {
        var cut = await RenderizarAsync();

        cut.Markup.Should().Contain("Sin alertas");
        cut.Markup.Should().Contain("Todo lo que piden tus Centros está en regla.");
        cut.Markup.Should().NotContain("Ninguna alerta con este estado");
    }

    [Fact]
    public async Task Quitar_el_filtro_devuelve_la_lista_completa()
    {
        var cut = await RenderizarAsync(estado: nameof(EstadoDocumento.Proximo), Alerta(EstadoDocumento.Vencido));
        cut.Markup.Should().Contain("Ninguna alerta con este estado", "es el punto de partida de este caso");

        await cut.Find(".estado-vacio button").ClickAsync();
        await AbrirGruposAsync(cut);

        cut.Markup.Should().NotContain("Ninguna alerta con este estado");
        cut.Find("table.tabla-datos").TextContent.Should().Contain("Reconocimiento médico");
    }

    [Fact]
    public async Task Con_alertas_del_estado_filtrado_no_se_pinta_ningun_estado_vacio()
    {
        var cut = await RenderizarAsync(estado: nameof(EstadoDocumento.Vencido), Alerta(EstadoDocumento.Vencido));

        cut.Markup.Should().NotContain("Ninguna alerta con este estado");
        cut.Markup.Should().NotContain("Sin alertas");
        cut.Find("table.tabla-datos").TextContent.Should().Contain("Reconocimiento médico");
    }

    // P0-9a (FS-03 a FS-06): con alcance cero —sin ninguna Asignación de Cartera
    // vigente en este Tenant— el vacío no es «Sin alertas»: la pantalla dice que
    // falta la Asignación de Cartera y a quién pedirla.
    private bool _alcanceCero;

    [Fact]
    public async Task Con_alcance_cero_y_sin_registros_dice_que_falta_la_Asignacion_de_Cartera()
    {
        _alcanceCero = true;

        var cut = await RenderizarAsync();

        cut.Find("[data-estado=sin-asignacion-cartera]").TextContent
            .Should().Contain("No tienes empresas asignadas").And.Contain("Coordinador CAE");
        cut.Markup.Should().NotContain("Sin alertas");
    }

    [Fact]
    public async Task Con_alcance_y_sin_registros_el_vacio_no_cambia()
    {
        _alcanceCero = false;

        var cut = await RenderizarAsync();

        cut.Markup.Should().Contain("Sin alertas");
        cut.FindAll("[data-estado=sin-asignacion-cartera]").Should().BeEmpty();
    }
}
