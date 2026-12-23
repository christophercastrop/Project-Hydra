using Bunit;
using CaeManager.Application.Comunicaciones.Commands.DescartarRecordatorioConversacion;
using CaeManager.Application.Comunicaciones.Commands.RestaurarRecordatorioConversacion;
using CaeManager.Application.Comunicaciones.Queries.ObtenerConversacionPorId;
using CaeManager.Application.Comunicaciones.Queries.ObtenerConversaciones;
using CaeManager.Application.Comunicaciones.Queries.ObtenerRecordatorioPropuestoConversacion;
using CaeManager.Domain.Common;
using CaeManager.Domain.Comunicaciones;
using CaeManager.Infrastructure.Identity;
using CaeManager.Web.Components.DesignSystem;
using CaeManager.Web.Features.Comunicaciones.Components;
using CaeManager.Web.Features.Comunicaciones.Pages;
using FluentAssertions;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace CaeManager.Web.Tests;

/// <summary>
/// Vista «Propuestas» de la bandeja (lienzo «Pulida: bandeja de la cartera», L-16, decisión D3): lista las conversaciones con un recordatorio
/// propuesto por Vega pendiente de revisar. Cada fila lleva «Propuesto por Vega» (distintivo de sistema), a quién saldría y «Revisar propuesta»,
/// que abre la conversación con la fila «Propuesto» de siempre. La vista se ve con cualquier rol; «Revisar propuesta», solo con un rol que escribe.
/// El filtro lo aplica el servidor (<c>SoloConRecordatorioPropuesto</c>); aquí se fija lo que la pantalla manda y lo que pinta con lo que vuelve.
/// </summary>
public partial class ComunicacionesGen2Tests
{
    private const string Destinatario = "carmen.ruiz@refrielectric.es";

    /// <summary>Tres conversaciones vivas; dos con propuesta de Vega pendiente (una con destinatario conocido, otra sin).</summary>
    private (Escenario Escenario, IRenderedComponent<Bandeja> Cut, MediadorControlado Mediador) RenderizarConPropuestas(bool conPropuestas = true)
    {
        var escenario = new Escenario();
        escenario.Conversaciones.AddRange([
            Conversacion("Certificado sin respuesta", ClienteRefrielectric)
                with { RecordatorioPropuesto = conPropuestas, RecordatorioPropuestoDestinatario = conPropuestas ? Destinatario : null },
            Conversacion("Alta sin respuesta", ClienteEbro) with { RecordatorioPropuesto = conPropuestas },
            Conversacion("Hilo sin propuesta", ClienteRefrielectric)]);
        escenario.Detalle = id => DetalleDe(escenario.Conversaciones.Single(c => c.Id == id));
        var (cut, mediador) = Renderizar(escenario);
        return (escenario, cut, mediador);
    }

    private static IReadOnlyList<AngleSharp.Dom.IElement> FilasDeLaLista(IRenderedComponent<Bandeja> cut) => cut.FindAll(".bandeja-lista .bandeja-fila");

    [Fact]
    public async Task Propuestas_esta_en_Mas_vistas_con_la_cifra_de_las_conversaciones_con_propuesta_pendiente()
    {
        var (_, cut, _) = RenderizarConPropuestas();
        await AbrirPanelDeVistasAsync(cut);
        await cut.Find(".bandeja-vista-mas").ClickAsync(new MouseEventArgs());

        NombresDeVista(cut).Should().Contain("Propuestas");
        CifraDeVista(cut, "Propuestas").Should().Be("2", "solo dos de las tres conversaciones tienen una propuesta pendiente");
        CifraDeVista(cut, "Abiertas").Should().Be("3");
    }

    [Fact]
    public async Task Elegir_Propuestas_manda_el_filtro_de_propuesta_pendiente_sobre_las_abiertas_y_no_otro()
    {
        var (_, cut, mediador) = RenderizarConPropuestas();

        await ElegirVistaAsync(cut, "Propuestas", enMasVistas: true);

        var consulta = ConsultasDeLista(mediador).Last();
        consulta.SoloConRecordatorioPropuesto.Should().BeTrue();
        consulta.GrupoEstado.Should().Be(GrupoEstadoConversacion.Abiertas, "una propuesta solo existe mientras la conversación espera: es una vista de las vivas");
        (consulta.SoloAsignadasAMi, consulta.SoloEsperandoCliente, consulta.SoloSinAsignar, consulta.SoloFueraDeSla)
            .Should().Be((false, false, false, false), "los demás filtros de vista no se arrastran");
        DisparadorDeVista(cut).QuerySelector(".bandeja-vista-v")!.TextContent.Trim().Should().Be("Propuestas · 2");
        cut.Find(".bandeja-lis-cab-titulo").TextContent.Trim().Should().Be("Propuestas");
    }

    [Fact]
    public async Task Las_demas_vistas_no_piden_propuestas_y_Abiertas_las_deja_de_pedir_al_volver()
    {
        var (_, cut, mediador) = RenderizarConPropuestas();
        ConsultasDeLista(mediador).Should().OnlyContain(q => !q.SoloConRecordatorioPropuesto,
            "la carga inicial no filtra por propuesta: solo el recuento de la vista, de una fila, y la vista misma lo piden");

        await ElegirVistaAsync(cut, "Propuestas", enMasVistas: true);
        await ElegirVistaAsync(cut, "Abiertas");

        ConsultasDeLista(mediador).Last().SoloConRecordatorioPropuesto.Should().BeFalse();
        cut.FindAll(".propuestas-cab").Should().BeEmpty("la cabecera de la vista es solo de la vista");
        AsuntosVisibles(cut).Should().HaveCount(3);
    }

    [Fact]
    public async Task La_vista_lista_solo_las_conversaciones_con_propuesta_y_su_cabecera_dice_que_ninguna_sale_sin_aprobacion()
    {
        var (_, cut, _) = RenderizarConPropuestas();

        await ElegirVistaAsync(cut, "Propuestas", enMasVistas: true);

        AsuntosVisibles(cut).Should().BeEquivalentTo(["Certificado sin respuesta", "Alta sin respuesta"]);
        var cabecera = cut.Find(".propuestas-cab");
        cabecera.TextContent.Should().Contain("Propuesto por Vega");
        cabecera.TextContent.Should().Contain("Correos que Vega propone enviar. Ninguno sale sin tu aprobación.");
        cabecera.QuerySelector(".badge-sistema").Should().NotBeNull("el distintivo de la cabecera es el de sistema, en cian");
    }

    [Fact]
    public async Task Cada_fila_dice_Propuesto_por_Vega_con_el_distintivo_de_sistema_y_a_quien_saldria()
    {
        var (_, cut, _) = RenderizarConPropuestas();
        await ElegirVistaAsync(cut, "Propuestas", enMasVistas: true);

        var filas = FilasDeLaLista(cut);

        filas.Should().HaveCount(2);
        foreach (var fila in filas)
        {
            var distintivo = fila.QuerySelector("[data-testid='distintivo-vega'].badge-sistema");
            distintivo.Should().NotBeNull();
            distintivo!.TextContent.Trim().Should().Be("Propuesto por Vega");
        }

        var conDestino = filas.Single(f => f.QuerySelector(".bandeja-fila-asunto")!.TextContent.Trim() == "Certificado sin respuesta");
        conDestino.QuerySelector(".fila-propuesta-para")!.TextContent.Trim().Should().Be($"Para {Destinatario}");
        var sinDestino = filas.Single(f => f.QuerySelector(".bandeja-fila-asunto")!.TextContent.Trim() == "Alta sin respuesta");
        sinDestino.QuerySelector(".fila-propuesta-para").Should().BeNull("sin un entrante al que responder no se inventa un destinatario");
    }

    [Fact]
    public async Task Revisar_propuesta_aparece_con_un_rol_que_escribe_en_cada_fila()
    {
        var (_, cut, _) = RenderizarConPropuestas();
        await ElegirVistaAsync(cut, "Propuestas", enMasVistas: true);

        cut.FindAll("[data-testid='revisar-propuesta']").Select(b => b.TextContent.Trim())
            .Should().Equal("Revisar propuesta", "Revisar propuesta");
    }

    [Fact]
    public async Task Con_el_rol_de_consulta_la_vista_se_ve_con_su_fila_y_su_distintivo_pero_sin_Revisar_propuesta()
    {
        this.ConRolDeEscritura(Roles.Consulta);
        var (_, cut, _) = RenderizarConPropuestas();

        await ElegirVistaAsync(cut, "Propuestas", enMasVistas: true);

        AsuntosVisibles(cut).Should().BeEquivalentTo(["Certificado sin respuesta", "Alta sin respuesta"], "la vista se ve en todos los roles");
        cut.FindAll("[data-testid='distintivo-vega']").Should().HaveCount(3, "el distintivo de la cabecera y el de cada fila");
        cut.FindAll("[data-testid='revisar-propuesta']").Should().BeEmpty("aprobar o descartar escribe: Consulta no ve la acción");
        cut.FindAll(".fila-propuesta-para").Should().ContainSingle("el «Para» es información, no una acción");
    }

    [Fact]
    public async Task Revisar_propuesta_abre_la_conversacion_con_la_fila_Propuesto_de_siempre()
    {
        var (escenario, cut, mediador) = RenderizarConPropuestas();
        var elegida = escenario.Conversaciones.Single(c => c.Asunto == "Alta sin respuesta").Id;
        await ElegirVistaAsync(cut, "Propuestas", enMasVistas: true);
        var fila = FilasDeLaLista(cut).Single(f => f.QuerySelector(".bandeja-fila-asunto")!.TextContent.Trim() == "Alta sin respuesta");

        await fila.QuerySelector("[data-testid='revisar-propuesta']")!.ClickAsync(new MouseEventArgs());

        TituloAbierto(cut).Should().Be("Alta sin respuesta");
        mediador.Enviados.OfType<ObtenerConversacionPorIdQuery>().Select(q => q.Id).Should().Contain(elegida);
        mediador.Enviados.OfType<ObtenerRecordatorioPropuestoConversacionQuery>().Select(q => q.ConversacionId).Should().Contain(elegida,
            "abrir la conversación pinta la fila «Propuesto», que es lo que ya existía: la vista no añade otra vía de revisión");
    }

    [Fact]
    public async Task Sin_propuestas_la_vista_dice_Sin_propuestas_y_cuando_las_propone_Vega()
    {
        var (_, cut, _) = RenderizarConPropuestas(conPropuestas: false);

        await ElegirVistaAsync(cut, "Propuestas", enMasVistas: true);

        await cut.WaitForAssertionAsync(() =>
        {
            TituloDelVacio(cut).Should().Be("Sin propuestas");
            TextoDelVacio(cut).Should().Be("Vega propone un recordatorio cuando una conversación de correo lleva dos días laborables esperando respuesta.");
        }, PlazoEspera);
        cut.FindAll(".bandeja-al-dia").Should().BeEmpty("«Al día» es solo de la vista por defecto");
    }

    [Fact]
    public async Task Cada_Revisar_propuesta_dice_de_que_conversacion_es_para_quien_lee_la_pantalla_con_un_lector()
    {
        var (_, cut, _) = RenderizarConPropuestas();
        await ElegirVistaAsync(cut, "Propuestas", enMasVistas: true);

        cut.FindAll("[data-testid='revisar-propuesta']").Select(b => b.GetAttribute("aria-label"))
            .Should().BeEquivalentTo(["Revisar propuesta de «Certificado sin respuesta»", "Revisar propuesta de «Alta sin respuesta»"],
                "el nombre accesible empieza por el texto visible y dice de qué conversación es");
    }

    private static IReadOnlyList<AngleSharp.Dom.IElement> FilasDeLaTabla(IRenderedComponent<Bandeja> cut) =>
        cut.FindAll(".tabla-conversaciones-fila:not(.tabla-conversaciones-cabecera)");

    private static async Task VerTablaAsync(IRenderedComponent<Bandeja> cut)
    {
        await cut.Find(".bandeja-lista .bandeja-lis-cab .bandeja-mini").ClickAsync(new MouseEventArgs());
        cut.WaitForAssertion(() => cut.FindAll(".tabla-conversaciones").Should().ContainSingle());
    }

    [Fact]
    public async Task En_el_modo_tabla_cada_fila_de_Propuestas_lleva_el_distintivo_a_quien_saldria_y_Revisar_propuesta_que_abre_la_conversacion()
    {
        var (escenario, cut, mediador) = RenderizarConPropuestas();
        var elegida = escenario.Conversaciones.Single(c => c.Asunto == "Alta sin respuesta").Id;
        await ElegirVistaAsync(cut, "Propuestas", enMasVistas: true);

        await VerTablaAsync(cut);

        var cabecera = cut.Find(".propuestas-cab");
        cabecera.TextContent.Should().Contain("Ninguno sale sin tu aprobación");
        cabecera.QuerySelector(".badge-sistema").Should().NotBeNull();
        var filas = FilasDeLaTabla(cut);
        filas.Should().HaveCount(2);
        foreach (var fila in filas)
        {
            fila.QuerySelector("[data-testid='distintivo-vega'].badge-sistema")!.TextContent.Trim().Should().Be("Propuesto por Vega",
                "la tabla no puede enseñar las propuestas como conversaciones ordinarias");
            fila.QuerySelector("[data-testid='revisar-propuesta']")!.TextContent.Trim().Should().Be("Revisar propuesta");
        }

        cut.FindAll(".tabla-propuesta-para").Select(p => p.TextContent.Trim()).Should().Equal([$"Para {Destinatario}"],
            "solo la que tiene un entrante al que responder dice a quién saldría");
        var deLaElegida = filas.Single(f => f.QuerySelector(".tabla-conversaciones-asunto button")!.TextContent.Trim() == "Alta sin respuesta");
        deLaElegida.QuerySelector("[data-testid='revisar-propuesta']")!.GetAttribute("aria-label").Should().Be("Revisar propuesta de «Alta sin respuesta»");

        await deLaElegida.QuerySelector("[data-testid='revisar-propuesta']")!.ClickAsync(new MouseEventArgs());

        TituloAbierto(cut).Should().Be("Alta sin respuesta");
        mediador.Enviados.OfType<ObtenerRecordatorioPropuestoConversacionQuery>().Select(q => q.ConversacionId).Should().Contain(elegida,
            "igual que en la lista: abre la conversación con la fila «Propuesto» de siempre");
    }

    [Fact]
    public async Task En_el_modo_tabla_con_el_rol_de_consulta_Propuestas_lleva_el_distintivo_pero_no_Revisar_propuesta()
    {
        this.ConRolDeEscritura(Roles.Consulta);
        var (_, cut, _) = RenderizarConPropuestas();
        await ElegirVistaAsync(cut, "Propuestas", enMasVistas: true);

        await VerTablaAsync(cut);

        FilasDeLaTabla(cut).Should().HaveCount(2).And.OnlyContain(f => f.QuerySelector("[data-testid='distintivo-vega']") != null);
        cut.FindAll("[data-testid='revisar-propuesta']").Should().BeEmpty("aprobar o descartar escribe: Consulta no ve la acción");
    }

    /// <summary>
    /// Dos conversaciones con propuesta; descartar la de «Certificado sin respuesta» la quita del doble del mediador, como haría el servidor,
    /// de modo que la recarga de la lista se ve en la pantalla: su fila desaparece y la cifra de la vista baja.
    /// </summary>
    private (Escenario Escenario, IRenderedComponent<Bandeja> Cut, MediadorControlado Mediador, ConversacionListaDto Descartable)
        RenderizarConPropuestaDescartable(LoggerQueGuarda? logger = null)
    {
        if (logger is not null) Services.AddSingleton<ILogger<Bandeja>>(logger);
        var escenario = new Escenario();
        var descartable = Conversacion("Certificado sin respuesta", ClienteRefrielectric) with { RecordatorioPropuesto = true, RecordatorioPropuestoDestinatario = Destinatario };
        escenario.Conversaciones.AddRange([descartable, Conversacion("Alta sin respuesta", ClienteEbro) with { RecordatorioPropuesto = true }]);
        escenario.Detalle = id => DetalleDe(escenario.Conversaciones.Single(c => c.Id == id));
        escenario.Interceptar = p => p switch
        {
            ObtenerRecordatorioPropuestoConversacionQuery q when q.ConversacionId == descartable.Id
                && escenario.Conversaciones.Single(c => c.Id == descartable.Id).RecordatorioPropuesto => Ya(new RecordatorioPropuestoDto(
                    Guid.NewGuid(), new DateTime(2026, 10, 16, 8, 0, 0, DateTimeKind.Utc), new DateTime(2026, 10, 20, 5, 0, 0, DateTimeKind.Utc),
                    Guid.NewGuid(), Destinatario)),
            DescartarRecordatorioConversacionCommand c => Ya(CambiarPropuesta(escenario, c.ConversacionId, pendiente: false)),
            RestaurarRecordatorioConversacionCommand c => Ya(CambiarPropuesta(escenario, c.ConversacionId, pendiente: true)),
            _ => null
        };
        var (cut, mediador) = Renderizar(escenario);
        return (escenario, cut, mediador, descartable);
    }

    private static Result CambiarPropuesta(Escenario escenario, Guid conversacionId, bool pendiente)
    {
        var indice = escenario.Conversaciones.FindIndex(c => c.Id == conversacionId);
        escenario.Conversaciones[indice] = escenario.Conversaciones[indice] with { RecordatorioPropuesto = pendiente };
        return Result.Exito();
    }

    private static async Task<IRenderedComponent<RecordatorioPropuesto>> DescartarDesdeElHiloAsync(IRenderedComponent<Bandeja> cut, string asunto)
    {
        await SeleccionarFila(cut, asunto);
        cut.WaitForAssertion(() => cut.FindAll(".recordatorio-propuesto").Should().ContainSingle());
        var recordatorio = cut.FindComponent<RecordatorioPropuesto>();
        await recordatorio.FindAll("button").Single(b => b.TextContent.Trim() == "Revisar").ClickAsync(new MouseEventArgs());
        await recordatorio.FindAll(".drawer-pie button").Single(b => b.TextContent.Trim() == "Descartar").ClickAsync(new MouseEventArgs());
        return recordatorio;
    }

    private ToastMensaje AvisoConDeshacer() =>
        Services.GetRequiredService<ToastService>().Mensajes.Single(m => m.TextoAccion == "Deshacer" && m.OnAccion is not null);

    [Fact]
    public async Task Descartar_la_propuesta_desde_el_hilo_quita_su_fila_de_la_vista_y_baja_la_cifra()
    {
        var (_, cut, _, descartable) = RenderizarConPropuestaDescartable();
        await ElegirVistaAsync(cut, "Propuestas", enMasVistas: true);
        AsuntosVisibles(cut).Should().BeEquivalentTo(["Certificado sin respuesta", "Alta sin respuesta"]);
        DisparadorDeVista(cut).QuerySelector(".bandeja-vista-v")!.TextContent.Trim().Should().Be("Propuestas · 2");

        await DescartarDesdeElHiloAsync(cut, descartable.Asunto);

        cut.WaitForAssertion(() =>
        {
            AsuntosVisibles(cut).Should().Equal(["Alta sin respuesta"], "descartada, ya no tiene una propuesta pendiente que revisar");
            DisparadorDeVista(cut).QuerySelector(".bandeja-vista-v")!.TextContent.Trim().Should().Be("Propuestas · 1");
        }, PlazoEspera);
    }

    [Fact]
    public async Task Deshacer_el_descarte_con_otra_conversacion_abierta_restaura_la_propuesta_y_recarga_la_lista_de_la_pagina()
    {
        var (_, cut, mediador, descartable) = RenderizarConPropuestaDescartable();
        await ElegirVistaAsync(cut, "Propuestas", enMasVistas: true);
        await DescartarDesdeElHiloAsync(cut, descartable.Asunto);
        cut.WaitForAssertion(() => AsuntosVisibles(cut).Should().Equal(["Alta sin respuesta"]), PlazoEspera);
        var deshacer = AvisoConDeshacer();
        await SeleccionarFila(cut, "Alta sin respuesta");
        TituloAbierto(cut).Should().Be("Alta sin respuesta");

        await cut.InvokeAsync(deshacer.OnAccion!);

        mediador.Enviados.OfType<RestaurarRecordatorioConversacionCommand>().Select(c => c.ConversacionId).Should().Equal([descartable.Id]);
        cut.WaitForAssertion(() =>
        {
            AsuntosVisibles(cut).Should().BeEquivalentTo(["Certificado sin respuesta", "Alta sin respuesta"],
                "la fila «Propuesto» ya enseña otra conversación, pero la lista es de la página, que sigue viva");
            DisparadorDeVista(cut).QuerySelector(".bandeja-vista-v")!.TextContent.Trim().Should().Be("Propuestas · 2");
        }, PlazoEspera);
    }

    [Fact]
    public async Task Deshacer_el_descarte_con_la_pagina_ya_retirada_restaura_la_propuesta_sin_tocar_la_pagina()
    {
        var logger = new LoggerQueGuarda();
        var (_, cut, mediador, descartable) = RenderizarConPropuestaDescartable(logger);
        await ElegirVistaAsync(cut, "Propuestas", enMasVistas: true);
        await DescartarDesdeElHiloAsync(cut, descartable.Asunto);
        cut.WaitForAssertion(() => AsuntosVisibles(cut).Should().Equal(["Alta sin respuesta"]), PlazoEspera);
        var deshacer = AvisoConDeshacer();
        await CierreDePagina.CerrarPaginaAsync(cut, this);
        var listasAntes = ListasPedidas(mediador);

        await cut.InvokeAsync(deshacer.OnAccion!);

        mediador.Enviados.OfType<RestaurarRecordatorioConversacionCommand>().Select(c => c.ConversacionId).Should().Equal([descartable.Id],
            "el aviso sobrevive a la página: el descarte se deshace igualmente");
        ListasPedidas(mediador).Should().Be(listasAntes, "la página ya no se ve: no hay lista que recargar");
        logger.Entradas.Should().BeEmpty("cargar la lista de una página retirada pediría el token de un ciclo ya liberado y lo registraría como error");
    }

    private sealed class LoggerQueGuarda : ILogger<Bandeja>
    {
        public List<(LogLevel Nivel, string Mensaje)> Entradas { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Entradas.Add((logLevel, formatter(state, exception)));
    }
}
