using AngleSharp.Dom;
using Bunit;
using CaeManager.Application.Common;
using CaeManager.Application.Comunicaciones.Queries.ObtenerConversaciones;
using CaeManager.Application.Comunicaciones.Queries.ObtenerMensajesBuzonPersonal;
using CaeManager.Application.Integraciones.Queries.ObtenerConexionesIntegracion;
using CaeManager.Domain.Comunicaciones;
using CaeManager.Domain.Integraciones;
using CaeManager.Web.Features.Comunicaciones.Pages;
using FluentAssertions;
using Microsoft.AspNetCore.Components.Web;
using Xunit;

namespace CaeManager.Web.Tests;

/// <summary>
/// Estados de la lista de la bandeja por vista (lienzo «Pulida: bandeja de la cartera», L-14 y L-15): cargando con cuatro esqueletos y
/// «Cargando…», error con «No pudimos cargar la lista» y «Recargar la lista», y los vacíos «Al día», «Sin resultados», «Sin buzones
/// conectados» y «Nada en «vista»». «Al día» es el vacío de «Abiertas», la vista por defecto (DN-O): con solo conversaciones
/// archivadas sigue diciendo «Al día». «Sin propuestas» (vista Propuestas, L-16) lo fija <c>ComunicacionesGen2Tests.VistaPropuestas.cs</c>.
/// </summary>
public partial class ComunicacionesGen2Tests
{
    /// <summary>
    /// Las lecturas de conexiones de la página, sin la de la banda de error de buzón (L-3): la carga inicial la hace siempre, una vez, al
    /// final, y es la misma consulta que la comprobación de «Sin buzones conectados»; estos casos cuentan solo esta última.
    /// </summary>
    private static int ConsultasDeConexiones(MediadorControlado mediador) =>
        mediador.Enviados.OfType<ObtenerConexionesIntegracionQuery>().Count() - 1;

    private static string TituloDelVacio(IRenderedComponent<Bandeja> cut) => cut.Find(".bandeja-lista .estado-vacio h3").TextContent.Trim();

    private static string TextoDelVacio(IRenderedComponent<Bandeja> cut) => cut.Find(".bandeja-lista .estado-vacio p").TextContent.Trim();

    // ---------------------------------------------------------------- cargando (L-13/L-14)

    [Fact]
    public void Mientras_carga_la_lista_se_pintan_cuatro_esqueletos_y_Cargando()
    {
        var escenario = new Escenario();
        var pendiente = new TaskCompletionSource<object?>();
        escenario.Interceptar = p => p is ObtenerConversacionesQuery ? pendiente.Task : null;
        var (cut, _) = Renderizar(escenario);

        cut.FindAll(".bandeja-lista .esqueleto-lista .esqueleto-fila").Should().HaveCount(4, "el lienzo dibuja cuatro esqueletos");
        cut.Find(".bandeja-lista .bandeja-cargando-texto").TextContent.Trim().Should().Be("Cargando…");
        cut.FindAll(".bandeja-lista .estado-vacio").Should().BeEmpty("mientras carga no hay vacío ni error");
        cut.FindAll(".bandeja-lista .carga-lista .esqueleto-lista").Should().ContainSingle("la geometría del lienzo se acota a la carga de la lista");
    }

    [Fact]
    public void El_esqueleto_del_buzon_personal_no_lleva_la_geometria_de_la_lista()
    {
        var escenario = new Escenario();
        var pendiente = new TaskCompletionSource<object?>();
        escenario.Interceptar = p => p is ObtenerMensajesBuzonPersonalQuery ? pendiente.Task : null;
        var (cut, _) = Renderizar(escenario, "comunicaciones?vista=personal");

        cut.FindAll(".bandeja-lista .esqueleto-lista").Should().ContainSingle();
        cut.FindAll(".carga-lista").Should().BeEmpty("el buzón personal no es la carga de la lista de conversaciones");
    }

    // ---------------------------------------------------------------- error (L-14)

    [Fact]
    public void Si_la_lista_falla_el_error_dice_el_titulo_y_el_texto_del_lienzo_y_solo_ofrece_Recargar_la_lista()
    {
        var escenario = new Escenario();
        escenario.Interceptar = p => p is ObtenerConversacionesQuery ? Task.FromException<object?>(new InvalidOperationException("boom")) : null;
        var (cut, _) = Renderizar(escenario);

        TituloDelVacio(cut).Should().Be("No pudimos cargar la lista");
        TextoDelVacio(cut).Should().Be("Las conversaciones siguen guardadas. Vuelve a intentarlo en unos segundos.");
        cut.FindAll(".bandeja-lista .estado-vacio button").Select(b => b.TextContent.Trim()).Should().Equal("Recargar la lista");
        cut.FindAll(".bandeja-lista .bandeja-al-dia").Should().BeEmpty();
    }

    [Fact]
    public async Task En_modo_tabla_el_error_tambien_ofrece_Recargar_la_lista()
    {
        var escenario = new Escenario();
        escenario.Interceptar = p => p is ObtenerConversacionesQuery ? Task.FromException<object?>(new InvalidOperationException("boom")) : null;
        var (cut, _) = Renderizar(escenario);

        await cut.Find(".bandeja-lis-cab .bandeja-mini").ClickAsync(new MouseEventArgs());

        await cut.WaitForAssertionAsync(() =>
            cut.FindAll(".bandeja-centro .estado-vacio button").Select(b => b.TextContent.Trim()).Should().Equal("Recargar la lista"), PlazoEspera);
    }

    // ---------------------------------------------------------------- vacíos (L-15)

    [Fact]
    public void Sin_conversaciones_en_la_vista_por_defecto_dice_Al_dia_en_texto_apagado_y_No_quedan_conversaciones()
    {
        var (cut, mediador) = Renderizar(new Escenario());

        cut.Find(".bandeja-lista .bandeja-al-dia span").TextContent.Trim().Should().Be("Al día");
        cut.FindAll(".bandeja-lista .bandeja-al-dia .badge").Should().BeEmpty("en el lienzo «Al día» es texto apagado, no un distintivo");
        TituloDelVacio(cut).Should().Be("No quedan conversaciones");
        TextoDelVacio(cut).Should().Be("Los mensajes nuevos entrarán en su buzón.");
        cut.FindAll(".bandeja-lista .estado-vacio button").Should().BeEmpty("sin filtros no hay nada que quitar");
        ConsultasDeConexiones(mediador).Should().Be(1, "con la lista vacía y sin filtros se comprueba que haya algún buzón conectado");
    }

    [Fact]
    public void Una_busqueda_sin_resultados_dice_Sin_resultados_con_el_texto_del_lienzo_y_no_dice_Al_dia()
    {
        var (cut, mediador) = Renderizar(new Escenario(), "comunicaciones?q=zzz");

        TituloDelVacio(cut).Should().Be("Sin resultados");
        TextoDelVacio(cut).Should().Be("Prueba con otro término.");
        cut.FindAll(".bandeja-al-dia").Should().BeEmpty();
        cut.FindAll(".bandeja-lista .estado-vacio button").Select(b => b.TextContent.Trim()).Should().Equal("Quitar los filtros");
        ConsultasDeConexiones(mediador).Should().Be(0, "con una búsqueda puesta el vacío no puede ser «Sin buzones conectados»");
    }

    [Fact]
    public void Un_filtro_de_Mas_filtros_sin_resultados_dice_Sin_resultados_con_el_texto_de_filtros_que_el_lienzo_no_tiene()
    {
        var (cut, _) = Renderizar(new Escenario(), "comunicaciones?estado=Resuelta");

        TituloDelVacio(cut).Should().Be("Sin resultados");
        TextoDelVacio(cut).Should().Be("Prueba con otro término o quita los filtros.");
        cut.FindAll(".bandeja-al-dia").Should().BeEmpty();
    }

    [Fact]
    public void Sin_ningun_buzon_conectado_y_sin_conversaciones_dice_Sin_buzones_conectados_y_no_dice_Al_dia()
    {
        var escenario = new Escenario();
        escenario.ConexionesBuzon.Clear();
        var (cut, _) = Renderizar(escenario);

        TituloDelVacio(cut).Should().Be("Sin buzones conectados");
        TextoDelVacio(cut).Should().Be("Conéctalos en Configuración, Integraciones.");
        cut.FindAll(".bandeja-al-dia").Should().BeEmpty();
        cut.FindAll(".bandeja-lista .estado-vacio button").Should().BeEmpty();
    }

    [Fact]
    public void Un_buzon_deshabilitado_o_personal_no_cuenta_como_buzon_conectado_de_la_bandeja()
    {
        var escenario = new Escenario();
        escenario.ConexionesBuzon.Clear();
        escenario.ConexionesBuzon.AddRange([
            new(Guid.NewGuid(), "off@example.invalid", "Apagado", null, null, EstadoConexionIntegracion.Deshabilitada, DateTime.UtcNow, null, null),
            new(Guid.NewGuid(), "mio@example.invalid", "Personal", null, null, EstadoConexionIntegracion.Habilitada, DateTime.UtcNow, Guid.NewGuid(), null)]);
        var (cut, _) = Renderizar(escenario);

        TituloDelVacio(cut).Should().Be("Sin buzones conectados");
    }

    [Fact]
    public void Con_conversaciones_no_se_pregunta_por_los_buzones()
    {
        var escenario = new Escenario();
        escenario.ConexionesBuzon.Clear();
        escenario.Conversaciones.Add(Conversacion("Certificado", ClienteRefrielectric));
        var (cut, mediador) = Renderizar(escenario);

        AsuntosVisibles(cut).Should().Equal(["Certificado"]);
        cut.FindAll(".bandeja-lista .estado-vacio").Should().BeEmpty();
        ConsultasDeConexiones(mediador).Should().Be(0);
    }

    [Fact]
    public void Si_no_se_puede_saber_si_hay_buzones_el_vacio_no_afirma_que_no_los_hay()
    {
        var escenario = new Escenario();
        escenario.Interceptar = p => p is ObtenerConexionesIntegracionQuery ? Task.FromException<object?>(new InvalidOperationException("sin acceso")) : null;
        var (cut, _) = Renderizar(escenario);

        TituloDelVacio(cut).Should().Be("No quedan conversaciones");
        cut.Find(".bandeja-lista .bandeja-al-dia span").TextContent.Trim().Should().Be("Al día");
    }

    [Fact]
    public async Task Un_chip_de_canal_sin_conversaciones_en_la_vista_por_defecto_dice_Sin_resultados_y_no_Al_dia()
    {
        var (cut, _) = RenderizarConUnaConversacion();

        await ChipsDeCanal(cut)[2].ClickAsync(new MouseEventArgs());

        await cut.WaitForAssertionAsync(() =>
        {
            TituloDelVacio(cut).Should().Be("Sin resultados");
            TextoDelVacio(cut).Should().Be("Prueba con otro término o quita los filtros.");
        }, PlazoEspera);
        cut.FindAll(".bandeja-al-dia").Should().BeEmpty("«Al día» junto a «Quitar los filtros» se contradice");
        cut.FindAll(".bandeja-lista .estado-vacio button").Select(b => b.TextContent.Trim()).Should().Equal("Quitar los filtros");
    }

    [Fact]
    public async Task Una_comprobacion_de_buzones_que_llega_tarde_no_pisa_la_lista_de_la_carga_vigente()
    {
        var escenario = new Escenario();
        escenario.Conversaciones.Add(Conversacion("Aviso por WhatsApp", ClienteRefrielectric) with { Canal = CanalConversacion.WhatsApp });
        var conexiones = new TaskCompletionSource<object?>(TaskCreationOptions.RunContinuationsAsynchronously);
        escenario.Interceptar = p => p switch
        {
            ObtenerConexionesIntegracionQuery => conexiones.Task,
            ObtenerConversacionesQuery { Canal: null, TamanoPagina: > 1 } => Task.FromResult<object?>(new ResultadoPaginado<ConversacionListaDto>([], 0, 1, 20)),
            _ => null
        };
        var (cut, _) = Renderizar(escenario);
        await ChipsDeCanal(cut)[2].ClickAsync(new MouseEventArgs());
        await cut.WaitForAssertionAsync(() => AsuntosVisibles(cut).Should().Equal(["Aviso por WhatsApp"]), PlazoEspera);

        // La primera carga (vacía, sin filtros) sigue esperando los buzones: al llegar ya no es la vigente.
        conexiones.SetResult(new List<ConexionIntegracionListaDto>());
        await Task.Delay(100); // solo da tiempo a la continuación; una espera corta no puede dar un falso fallo
        // Un render forzado: sin él, una carga obsoleta que ensuciara el estado no se vería en el DOM hasta el siguiente render.
        cut.Render();
        await cut.WaitForAssertionAsync(() => AsuntosVisibles(cut).Should().Equal(["Aviso por WhatsApp"]), PlazoEspera);
        cut.FindAll(".bandeja-lista .estado-vacio").Should().BeEmpty();
    }

    [Theory]
    [InlineData("Mías")]
    [InlineData("Esperando respuesta del Interlocutor")]
    [InlineData("Archivadas")]
    public async Task Una_vista_distinta_de_la_por_defecto_sin_conversaciones_dice_Nada_en_la_vista_y_Prueba_con_otra_vista_o_con_Todas(string vista)
    {
        var (cut, mediador) = Renderizar(new Escenario());

        await ElegirVistaAsync(cut, vista);

        await cut.WaitForAssertionAsync(() =>
        {
            TituloDelVacio(cut).Should().Be($"Nada en «{vista}»");
            TextoDelVacio(cut).Should().Be("Prueba con otra vista o con «Todas».");
        }, PlazoEspera);
        cut.FindAll(".bandeja-al-dia").Should().BeEmpty("«Al día» es solo de la vista por defecto");
        cut.FindAll(".bandeja-lista .estado-vacio button").Select(b => b.TextContent.Trim()).Should().Equal("Quitar los filtros");
        ConsultasDeConexiones(mediador).Should().Be(1, "solo la carga inicial, sin filtros, pregunta por los buzones");
    }

    [Fact]
    public async Task Con_solo_conversaciones_archivadas_Abiertas_dice_Al_dia_y_Archivadas_las_lista()
    {
        var escenario = new Escenario();
        escenario.Conversaciones.AddRange([
            Conversacion("Ya resuelta", ClienteRefrielectric, estado: EstadoConversacion.Resuelta),
            Conversacion("Ya cerrada", ClienteRefrielectric, estado: EstadoConversacion.Cerrada)]);
        var (cut, _) = Renderizar(escenario);

        cut.Find(".bandeja-lista .bandeja-al-dia span").TextContent.Trim().Should().Be("Al día", "no queda nada vivo por atender");
        TituloDelVacio(cut).Should().Be("No quedan conversaciones");
        AsuntosVisibles(cut).Should().BeEmpty();

        await ElegirVistaAsync(cut, "Archivadas");

        AsuntosVisibles(cut).Should().BeEquivalentTo(["Ya resuelta", "Ya cerrada"]);
        cut.FindAll(".bandeja-lista .estado-vacio").Should().BeEmpty();
    }

    [Fact]
    public async Task Quitar_los_filtros_desde_Nada_en_la_vista_vuelve_a_la_vista_por_defecto()
    {
        var escenario = new Escenario();
        escenario.Conversaciones.Add(Conversacion("Certificado sin asignar", ClienteRefrielectric));
        var (cut, _) = Renderizar(escenario);
        await ElegirVistaAsync(cut, "Mías");
        await cut.WaitForAssertionAsync(() => TituloDelVacio(cut).Should().Be("Nada en «Mías»"), PlazoEspera);

        await cut.Find(".bandeja-lista .estado-vacio button").ClickAsync(new MouseEventArgs());

        await cut.WaitForAssertionAsync(() => AsuntosVisibles(cut).Should().Equal(["Certificado sin asignar"]), PlazoEspera);
        cut.FindAll(".bandeja-lista .estado-vacio").Should().BeEmpty();
    }
}
