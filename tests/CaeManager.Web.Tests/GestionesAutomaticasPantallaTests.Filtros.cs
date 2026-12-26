using System.Globalization;
using System.Web;
using Bunit;
using CaeManager.Application.Configuracion;
using CaeManager.Application.Configuracion.Commands.EliminarFiltroGuardado;
using CaeManager.Application.Configuracion.Commands.GuardarFiltro;
using CaeManager.Application.Configuracion.Commands.GuardarVistaRecordada;
using CaeManager.Application.Configuracion.Commands.OlvidarVistaRecordada;
using CaeManager.Application.Configuracion.Queries;
using CaeManager.Application.Gestiones.Queries.GestionesAutomaticas;
using CaeManager.Domain.Gestiones;
using CaeManager.Web.Components.DesignSystem;
using CaeManager.Web.Features.Gestiones.Pages;
using FluentAssertions;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;

namespace CaeManager.Web.Tests;

/// <summary>Los filtros del listado en la URL, los filtros guardados y la vista recordada.</summary>
public partial class GestionesAutomaticasPantallaTests
{
    private NavigationManager Navegacion => Services.GetRequiredService<NavigationManager>();

    private Dictionary<string, string> ParametrosDeLaUrl()
    {
        var consulta = HttpUtility.ParseQueryString(new Uri(Navegacion.Uri).Query);
        return consulta.AllKeys.ToDictionary(k => k!, k => consulta[k]!);
    }

    /// <summary>Dos En curso (una de ellas, alta en CTAIMA) y una Cerrada.</summary>
    private static ListadoGestionesAutomaticasDto TresGestiones() => new(
        [
            Fila(Guid.NewGuid(), EstadoGestionAutomatica.EnCurso),
            Fila(Guid.NewGuid(), EstadoGestionAutomatica.EnCurso) with { Origen = OrigenGestionAutomatica.AltaDocumento, Plataformas = ["CTAIMA"] },
            Fila(Guid.NewGuid(), EstadoGestionAutomatica.Cerrada, hechos: 6, validados: 6)
        ],
        Recuentos());

    private IRenderedComponent<GestionesAutomaticas> Abrir(MediatorFalso m, string consulta = "")
    {
        m.Listado = TresGestiones();
        Navegacion.NavigateTo("gestiones/automaticas" + consulta);
        var cut = Render<GestionesAutomaticas>();
        cut.WaitForAssertion(() => cut.FindAll(".franja-estado button").Should().NotBeEmpty());
        return cut;
    }

    private static void Filas(IRenderedComponent<GestionesAutomaticas> cut, int esperadas) =>
        cut.WaitForAssertion(() => cut.FindAll("tbody tr").Count.Should().Be(esperadas));

    private static async Task PulsarEnFiltrosGuardadosAsync(IRenderedComponent<GestionesAutomaticas> cut, string item)
    {
        await cut.Find(".barra-filtros-pastillas .menu-acciones-disparador-pastilla[aria-label='Filtros guardados']")
            .ClickAsync(new MouseEventArgs());
        await cut.FindAll(".barra-filtros-pastillas [role=menuitem]")
            .Single(i => i.TextContent.Trim() == item).ClickAsync(new MouseEventArgs());
    }

    [Fact]
    public void Listado_la_busqueda_sin_tildes_encuentra_la_enie_tambien_con_cultura_es_ES()
    {
        var anterior = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("es-ES");
        try
        {
            var m = Montar();
            m.Listado = new ListadoGestionesAutomaticasDto(
                [
                    Fila(Guid.NewGuid(), EstadoGestionAutomatica.EnCurso) with { TitularNombre = "Begoña Muñoz" },
                    Fila(Guid.NewGuid(), EstadoGestionAutomatica.EnCurso)
                ],
                Recuentos());
            Navegacion.NavigateTo("gestiones/automaticas?q=munoz");

            var cut = Render<GestionesAutomaticas>();

            Filas(cut, 1);
        }
        finally
        {
            CultureInfo.CurrentCulture = anterior;
        }
    }

    [Theory]
    [InlineData("Todas")]
    [InlineData("Cerrada")]
    public async Task Listado_un_estado_que_no_es_el_de_inicio_se_puede_guardar_solo(string estado)
    {
        var m = Montar();
        var cut = Abrir(m, "?estado=" + estado);

        await PulsarEnFiltrosGuardadosAsync(cut, "Guardar filtro");
        await cut.Find("[role=dialog] input").InputAsync(new ChangeEventArgs { Value = "Por estado" });
        await cut.FindAll("[role=dialog] .modal-pie button").Single(b => b.TextContent.Trim() == "Guardar").ClickAsync(new MouseEventArgs());

        m.Enviados.OfType<GuardarFiltroCommand>().Should().ContainSingle()
            .Which.ValoresJson.Should().Be($"{{\"estado\":\"{estado}\"}}");
    }

    [Theory]
    [InlineData("Todas", 3)]
    [InlineData("Cerrada", 1)]
    public async Task Listado_Limpiar_todo_devuelve_el_estado_a_En_curso(string estado, int filasAntes)
    {
        var cut = Abrir(Montar(), "?estado=" + estado);
        Filas(cut, filasAntes);

        await cut.Find(".limpiar-filtros-barra").ClickAsync();

        Filas(cut, 2);
        ParametrosDeLaUrl().Should().BeEmpty();
        cut.FindAll(".limpiar-filtros-barra").Should().BeEmpty("«En curso», la vista de inicio, no es un filtro puesto");
    }

    [Theory]
    [InlineData("?estado=Todas", "No hay Gestiones automáticas en tu cartera.")]
    [InlineData("?estado=Cerrada", "No hay Gestiones con este estado en tu cartera.")]
    [InlineData("?q=nada", "No hay Gestiones con este estado en tu cartera.")]
    public void Listado_sin_ninguna_Gestion_no_culpa_a_los_filtros(string consulta, string descripcion)
    {
        var m = Montar();
        m.Listado = new ListadoGestionesAutomaticasDto([], Recuentos());
        Navegacion.NavigateTo("gestiones/automaticas" + consulta);

        var cut = Render<GestionesAutomaticas>();

        cut.WaitForAssertion(() => cut.Find("[data-estado='vacio']").TextContent.Should()
            .Contain("Sin Gestiones").And.Contain(descripcion).And.NotContain("con estos filtros"));
    }

    [Fact]
    public void Listado_entra_con_los_filtros_de_la_URL()
    {
        var cut = Abrir(Montar(), "?estado=Todas&origen=AltaDocumento&plataforma=CTAIMA");

        Filas(cut, 1);
        cut.Find(".ga-titulo-fila").TextContent.Should().StartWith("Subir ");
        cut.Find(".franja-estado [data-estado='EnCurso']").GetAttribute("aria-pressed").Should().Be("false");
    }

    [Fact]
    public async Task Listado_Todas_queda_en_la_URL_y_no_vuelve_a_En_curso()
    {
        var cut = Abrir(Montar());
        Filas(cut, 2);

        await cut.Find(".franja-estado [data-estado='EnCurso']").ClickAsync();

        Filas(cut, 3);
        ParametrosDeLaUrl().Should().BeEquivalentTo(new Dictionary<string, string> { ["estado"] = "Todas" });

        await cut.Find(".franja-estado [data-estado='EnCurso']").ClickAsync();

        Filas(cut, 2);
        ParametrosDeLaUrl().Should().BeEmpty("«En curso» es la vista de inicio: no se escribe en la URL");
    }

    [Theory]
    [InlineData("?estado=Inventado")]
    [InlineData("?origen=Inventado")]
    [InlineData("?empresa=no-es-un-identificador")]
    [InlineData("?estado=Inventado,Otro&accion=nada")]
    public void Listado_un_valor_desconocido_de_la_URL_se_ignora(string consulta)
    {
        var cut = Abrir(Montar(), consulta);

        Filas(cut, 2);
        cut.Find(".franja-estado [data-estado='EnCurso']").GetAttribute("aria-pressed").Should().Be("true");
        cut.FindAll("[data-estado='vacio']").Should().BeEmpty();
    }

    [Theory]
    [InlineData("?empresa=55555555-5555-5555-5555-555555555555", "Empresa gestionada: Sin Gestiones")]
    [InlineData("?plataforma=Otra", "Plataforma: Otra")]
    public async Task Listado_una_Empresa_o_plataforma_sin_Gestiones_explica_la_lista_vacia(string consulta, string etiqueta)
    {
        var cut = Abrir(Montar(), consulta);

        cut.Find("[data-estado='vacio']").TextContent.Should().Contain("Ninguna Gestión con estos filtros");
        cut.Markup.Should().Contain(etiqueta);

        await cut.Find("[data-estado='vacio'] button").ClickAsync();

        Filas(cut, 2);
        ParametrosDeLaUrl().Should().BeEmpty();
    }

    [Fact]
    public async Task Listado_guardar_un_filtro_envia_los_parametros_de_la_URL()
    {
        var m = Montar();
        var cut = Abrir(m, "?estado=Todas&origen=AltaDocumento&accion=nada");

        await PulsarEnFiltrosGuardadosAsync(cut, "Guardar filtro");
        await cut.Find("[role=dialog] input").InputAsync(new ChangeEventArgs { Value = "Altas" });
        await cut.FindAll("[role=dialog] .modal-pie button").Single(b => b.TextContent.Trim() == "Guardar").ClickAsync(new MouseEventArgs());

        var comando = m.Enviados.OfType<GuardarFiltroCommand>().Should().ContainSingle().Subject;
        comando.Pantalla.Should().Be(PantallasConFiltrosGuardados.GestionesAutomaticas);
        comando.ValoresJson.Should().Be("{\"origen\":\"AltaDocumento\",\"estado\":\"Todas\"}");
    }

    [Theory]
    [InlineData("{\"estado\":\"Todas\"}", 3, "Todas")]
    [InlineData("{\"estado\":\"Cerrada\"}", 1, "Cerrada")]
    [InlineData("{\"estado\":\"Inventado\"}", 2, null)]
    [InlineData("{\"plataforma\":\"CTAIMA\"}", 1, null)]
    public async Task Listado_aplicar_un_filtro_guardado_deja_la_URL_y_las_filas(string valoresJson, int filas, string? estado)
    {
        var m = Montar();
        m.FiltrosGuardados.Add(new FiltroGuardadoDto(Guid.NewGuid(), "Guardado", valoresJson, DateTime.UtcNow));
        var cut = Abrir(m, "?origen=" + nameof(OrigenGestionAutomatica.RenovacionDocumento));

        await PulsarEnFiltrosGuardadosAsync(cut, "Guardado");

        Filas(cut, filas);
        ParametrosDeLaUrl().GetValueOrDefault("estado").Should().Be(estado);
        ParametrosDeLaUrl().Should().NotContainKey("origen", "lo que el filtro no trae se quita");
    }

    [Theory]
    [InlineData(null, "q", "Laura")] // sin pastilla: el buscador
    [InlineData("Origen", "origen", nameof(OrigenGestionAutomatica.AltaDocumento))]
    [InlineData("Empresa gestionada", "empresa", "44444444-4444-4444-4444-444444444444")]
    [InlineData("Plataforma", "plataforma", "CTAIMA")]
    public async Task Listado_cambiar_la_busqueda_o_una_pastilla_escribe_su_parametro_en_la_URL(string? pastilla, string parametro, string valor)
    {
        var cut = Abrir(Montar());
        Filas(cut, 2);
        Task Cambiar(string nuevo) => pastilla is null
            ? cut.InvokeAsync(() => cut.FindComponent<BarraFiltros>().Instance.BusquedaChanged.InvokeAsync(nuevo))
            : Elegir(cut, pastilla, nuevo);

        await Cambiar(valor);

        ParametrosDeLaUrl().Should().BeEquivalentTo(new Dictionary<string, string> { [parametro] = valor });

        await Cambiar(string.Empty);

        ParametrosDeLaUrl().Should().BeEmpty("lo que está en su valor de inicio no se escribe");
    }

    [Fact]
    public async Task Listado_borrar_un_filtro_guardado_pide_confirmacion_y_lo_borra()
    {
        var m = Montar();
        var filtro = new FiltroGuardadoDto(Guid.NewGuid(), "Cerradas", "{\"estado\":\"Cerrada\"}", DateTime.UtcNow);
        m.FiltrosGuardados.Add(filtro);
        var cut = Abrir(m);

        await cut.Find(".barra-filtros-pastillas .menu-acciones-disparador-pastilla[aria-label='Filtros guardados']")
            .ClickAsync(new MouseEventArgs());
        await cut.Find(".barra-filtros-pastillas .menu-filtro-guardado-borrar").ClickAsync(new MouseEventArgs());

        m.Enviados.OfType<EliminarFiltroGuardadoCommand>().Should().BeEmpty("pulsar el aspa solo pide confirmación");

        await cut.FindAll("[role=dialog] button").Single(b => b.TextContent.Trim() == "Borrar filtro").ClickAsync(new MouseEventArgs());

        m.Enviados.OfType<EliminarFiltroGuardadoCommand>().Should().Equal([new EliminarFiltroGuardadoCommand(filtro.Id)]);
        cut.FindAll("[role=dialog]").Should().BeEmpty();
    }

    [Fact]
    public async Task Listado_recuerda_la_vista()
    {
        var m = Montar();
        var cut = Abrir(m);

        await cut.Find(".franja-estado [data-estado='EnCurso']").ClickAsync();

        // La escritura espera al rebote de la pieza y no repinta: se espera a que llegue el comando.
        await m.VistaGuardada.Task.WaitAsync(TimeSpan.FromSeconds(30));
        m.Enviados.OfType<GuardarVistaRecordadaCommand>().Should().Equal(
            [new GuardarVistaRecordadaCommand(PantallasConVistaRecordada.GestionesAutomaticas, "{\"estado\":\"Todas\"}")]);
    }

    [Fact]
    public async Task Listado_restaura_la_vista_recordada_y_Restablecer_vista_vuelve_a_En_curso()
    {
        var m = Montar();
        m.VistaRecordada = "{\"estado\":\"Todas\"}";
        var cut = Abrir(m);

        Filas(cut, 3);
        ParametrosDeLaUrl().Should().BeEquivalentTo(new Dictionary<string, string> { ["estado"] = "Todas" });

        await cut.Find("button.restablecer-vista-barra").ClickAsync(new MouseEventArgs());

        Filas(cut, 2);
        ParametrosDeLaUrl().Should().BeEmpty();
        m.Enviados.OfType<OlvidarVistaRecordadaCommand>().Should().Equal(
            [new OlvidarVistaRecordadaCommand(PantallasConVistaRecordada.GestionesAutomaticas)]);
    }
}
