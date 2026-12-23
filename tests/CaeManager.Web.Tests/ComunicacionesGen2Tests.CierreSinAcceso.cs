using Bunit;
using CaeManager.Application.Common;
using CaeManager.Application.Comunicaciones.Commands.CambiarPrioridadConversacion;
using CaeManager.Application.Comunicaciones.Commands.CrearNotaInternaConversacion;
using CaeManager.Application.Comunicaciones.Commands.ResponderConversacion;
using CaeManager.Application.Comunicaciones.Queries.ObtenerConversacionPorId;
using CaeManager.Application.Comunicaciones.Queries.ObtenerConversaciones;
using CaeManager.Application.Comunicaciones.Queries.ObtenerMacros;
using CaeManager.Application.Comunicaciones.Queries.ObtenerNotasInternasConversacion;
using CaeManager.Application.Reclamaciones.Queries.ObtenerReclamacionesEnviadas;
using CaeManager.Domain.Common;
using CaeManager.Web.Features.Comunicaciones.Components;
using CaeManager.Web.Features.Comunicaciones.Pages;
using FluentAssertions;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;

namespace CaeManager.Web.Tests;

/// <summary>
/// Qué queda en pantalla, y qué no, cuando la Conversación se cierra por falta de acceso: lo que puso el servidor, lo que estaba en
/// vuelo, la lista pedida antes y una página ya retirada. Las vías por las que se descubre están en <c>PerdidaDeAcceso</c>.
/// </summary>
public partial class ComunicacionesGen2Tests
{
    private static string TextoDelAviso(IRenderedComponent<Bandeja> cut) => cut.Find(".hilo-sin-acceso").TextContent;

    /// <summary>La siguiente lectura de la conversación dice que ya no se alcanza, y un mensaje de otra la provoca.</summary>
    private static async Task PerderElAccesoAsync(IRenderedComponent<Bandeja> cut, Escenario escenario)
    {
        var antes = escenario.Interceptar;
        escenario.Interceptar = p => p is ObtenerConversacionPorIdQuery ? Ya(null) : antes(p);
        await RecibirMensajeAsync(cut, Guid.NewGuid());
        cut.WaitForAssertion(() => cut.FindAll(".hilo-sin-acceso").Should().ContainSingle());
    }

    // ---------------------------------------------------------------- lo que puso el servidor en la respuesta

    private async Task<(IRenderedComponent<Bandeja> Cut, Escenario Escenario)> AbrirConTextoAutomaticoAsync(string origen)
    {
        var (escenario, _) = EscenarioConSugerencia();
        var plantilla = new MacroListaDto(Guid.NewGuid(), null, null, "Certificado", "<p>Falta el certificado.</p>", Guid.NewGuid());
        escenario.Macros.Add(plantilla);
        escenario.Interceptar = CentrosPorCliente;
        var (cut, _) = Renderizar(escenario);
        await SeleccionarFila(cut, AsuntoPerdido);
        switch (origen)
        {
            case "plantilla":
                await InvocarPrivado(cut, "AplicarMacro", plantilla.Id.ToString());
                break;
            case "formatos":
                await cut.Find(".composer-correo-prellenados select").ChangeAsync(new ChangeEventArgs { Value = CentroNorteId.ToString() });
                break;
            default:
                await Boton(cut, ".rs-bloque button", "Insertar para revisar").ClickAsync(new MouseEventArgs());
                break;
        }
        cut.FindComponent<ComposerBar>().Instance.Texto.Should().NotBeNullOrWhiteSpace("control: el texto automático está en el redactor");
        return (cut, escenario);
    }

    [Theory]
    [InlineData("plantilla")]
    [InlineData("formatos")]
    [InlineData("sugerencia")]
    public async Task Una_respuesta_que_llego_a_llevar_texto_automatico_no_se_conserva_aunque_se_haya_reescrito_y_el_aviso_lo_dice(string origen)
    {
        var (cut, escenario) = await AbrirConTextoAutomaticoAsync(origen);
        await Escribir(cut, "Lo reescribo entero con mis palabras");

        await PerderElAccesoAsync(cut, escenario);

        TextoRescatado(cut, "respuesta").Should().BeNull();
        TextoDelAviso(cut).Should().Contain("incluía texto añadido automáticamente");
        cut.Markup.Should().NotContain("Lo reescribo entero con mis palabras");
    }

    [Theory]
    [InlineData("plantilla", false)]
    [InlineData("formatos", false)]
    [InlineData("sugerencia", false)]
    [InlineData("plantilla", true)]
    [InlineData("formatos", true)]
    public async Task Tras_vaciar_o_enviar_la_respuesta_con_texto_automatico_lo_que_se_escribe_despues_si_se_conserva(string origen, bool enviando)
    {
        var (cut, escenario) = await AbrirConTextoAutomaticoAsync(origen);
        if (enviando) await Enviar(cut);
        else await Escribir(cut, string.Empty);
        cut.WaitForAssertion(() => cut.FindComponent<ComposerBar>().Instance.Texto.Should().BeNullOrEmpty());
        await Escribir(cut, "Esto es solo mío");

        await PerderElAccesoAsync(cut, escenario);

        TextoRescatado(cut, "respuesta").Should().Be("Esto es solo mío");
        TextoDelAviso(cut).Should().NotContain("automáticamente");
    }

    // ---------------------------------------------------------------- el sitio del aviso

    [Fact]
    public async Task El_historial_de_reclamaciones_no_tapa_el_aviso_y_vuelve_al_descartarlo()
    {
        var conversacion = Conversacion(AsuntoPerdido, ClienteRefrielectric);
        var escenario = new Escenario { Detalle = _ => DetalleDe(conversacion) };
        escenario.Conversaciones.Add(conversacion);
        escenario.Interceptar = p => p is ObtenerReclamacionesEnviadasQuery q
            ? Ya(new ResultadoPaginado<ReclamacionEnviadaDto>([], 0, q.Pagina, q.TamanoPagina)) : null;
        var (cut, _) = Renderizar(escenario, "comunicaciones?origen=reclamaciones");
        cut.WaitForAssertion(() => cut.FindComponents<HistorialReclamaciones>().Should().ContainSingle("control: se parte del historial"));
        await cut.InvokeAsync(() => cut.FindComponent<HistorialReclamaciones>().Instance.OnVerHilo.InvokeAsync(conversacion.Id));
        cut.WaitForAssertion(() => TituloAbierto(cut).Should().Be(AsuntoPerdido));

        await PerderElAccesoAsync(cut, escenario);

        DebeEstarCerradaSinContenido(cut);
        cut.FindComponents<HistorialReclamaciones>().Should().BeEmpty();

        await Boton(cut, ".bandeja-centro .hilo-editor-pie button", "Volver a la lista").ClickAsync(new MouseEventArgs());

        cut.WaitForAssertion(() => cut.FindComponents<HistorialReclamaciones>().Should().ContainSingle());
        cut.FindAll(".hilo-sin-acceso").Should().BeEmpty();
    }

    [Fact]
    public async Task En_modo_tabla_la_lista_se_ve_junto_al_aviso()
    {
        var (escenario, a, b, _) = TresConversaciones();
        var (cut, _) = Renderizar(escenario);
        await AbrirTablaAsync(cut);
        await SeleccionarFila(cut, a.Asunto);
        cut.WaitForAssertion(() => TituloAbierto(cut).Should().Be(a.Asunto));

        await PerderElAccesoAsync(cut, escenario);

        cut.FindAll(".bandeja-lista .bandeja-fila-asunto").Select(f => f.TextContent.Trim())
            .Should().Contain(b.Asunto).And.NotContain(a.Asunto);
    }

    [Theory]
    [InlineData("recordatorio")]
    [InlineData("reparto")]
    public async Task El_aviso_dice_que_se_pierden_los_cambios_del_recordatorio_y_del_reparto(string panel)
    {
        var (cut, escenario, _, _) = await AbrirConTodosLosComponentesAsync();
        if (panel == "recordatorio")
        {
            await cut.FindComponent<RecordatorioPropuesto>().FindAll("button").Single(b => b.TextContent.Trim() == "Revisar").ClickAsync(new MouseEventArgs());
            await cut.FindComponent<RecordatorioPropuesto>().Find("textarea").InputAsync(new ChangeEventArgs { Value = "Le recuerdo lo pendiente." });
        }
        else
        {
            await cut.Find("input[aria-label='Fecha de emisión de seguro.pdf']").ChangeAsync(new ChangeEventArgs { Value = "2026-03-01" });
        }

        await PerderElAccesoAsync(cut, escenario);

        TextoDelAviso(cut).Should().Contain("cambios en el recordatorio y en el reparto de adjuntos");
    }

    [Fact]
    public async Task Sin_nada_a_medias_el_aviso_no_habla_de_nada_perdido()
    {
        var (cut, escenario, _, _) = await AbrirConTodosLosComponentesAsync();

        await PerderElAccesoAsync(cut, escenario);

        TextoDelAviso(cut).Should().NotContain("no se ha conservado");
    }

    // ---------------------------------------------------------------- la nota interna y sus editores

    [Fact]
    public async Task El_editor_que_monta_una_recarga_recupera_la_nota_y_si_se_borra_no_se_conserva_la_antigua()
    {
        var (escenario, _, _) = HiloAbierto();
        var (cut, _) = Renderizar(escenario);
        await SeleccionarFila(cut, AsuntoPerdido);
        await EscribirNotaAsync(cut, "Nota a medias");
        var editor = cut.FindComponent<ComposerNotaInterna>().Instance;

        await InvocarPrivado(cut, "CargarDetalleAsync");

        var nuevo = cut.FindComponent<ComposerNotaInterna>().Instance;
        nuevo.Should().NotBeSameAs(editor, "control: la recarga desmontó el editor");
        nuevo.TextoSinGuardar.Should().Be("Nota a medias");

        await EscribirNotaAsync(cut, string.Empty);
        await PerderElAccesoAsync(cut, escenario);

        TextoRescatado(cut, "nota").Should().BeNull("la persona la había borrado");
    }

    /// <summary>La nota se guarda en A, se sale a B y se vuelve a A: su respuesta es de la primera apertura, no de la que hay ahora.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Una_nota_guardada_en_una_apertura_anterior_de_la_misma_conversacion_no_toca_lo_que_se_escribe_ahora(bool acabaBien)
    {
        var (escenario, a, b, _) = TresConversaciones();
        var retenida = Retenida();
        escenario.Interceptar = p => p is CrearNotaInternaConversacionCommand ? retenida.Task : null;
        var (cut, mediador) = Renderizar(escenario);
        await SeleccionarFila(cut, a.Asunto);
        await EscribirNotaAsync(cut, "La misma nota");
        var guardado = cut.Find(".composer-nota-interna .composer-acciones button").ClickAsync(new MouseEventArgs());
        await AbrirPorIdAsync(cut, b);
        await AbrirPorIdAsync(cut, a);
        await EscribirNotaAsync(cut, "La misma nota");
        var detalles = DetallesPedidos(mediador, a.Id);
        var notas = mediador.Enviados.OfType<ObtenerNotasInternasConversacionQuery>().Count();
        escenario.NotasInternas.Add(new NotaInternaDetalleDto(Guid.NewGuid(), Guid.NewGuid(), "La misma nota", DateTime.UtcNow));

        await cut.InvokeAsync(() => retenida.SetResult(acabaBien ? Result.Exito(Guid.NewGuid()) : Result.Fallo<Guid>(ConversacionNoEncontrada)));
        await guardado;

        TituloAbierto(cut).Should().Be(a.Asunto);
        cut.FindAll(".hilo-sin-acceso").Should().BeEmpty("el rechazo es de una apertura que ya no está");
        cut.FindComponent<ComposerNotaInterna>().Instance.TextoSinGuardar.Should().Be("La misma nota", "es otra nota, escrita después");
        DetallesPedidos(mediador, a.Id).Should().Be(detalles);
        mediador.Enviados.OfType<ObtenerNotasInternasConversacionQuery>().Should().HaveCount(acabaBien ? notas + 1 : notas,
            "la guardada se ve sin salir de la conversación");
    }

    // ---------------------------------------------------------------- lo que estaba en vuelo al cerrar

    [Theory]
    [InlineData("respuesta", true)]
    [InlineData("respuesta", false)]
    [InlineData("nota", true)]
    [InlineData("nota", false)]
    public async Task Lo_que_estaba_en_vuelo_al_cerrar_solo_queda_sin_enviar_si_acaba_mal(string que, bool acabaBien)
    {
        var (escenario, _, _) = HiloAbierto();
        var hilo = escenario.Interceptar;
        var retenida = Retenida();
        escenario.Interceptar = p => p is ResponderConversacionCommand or CrearNotaInternaConversacionCommand ? retenida.Task : hilo(p);
        var (cut, _) = Renderizar(escenario);
        await SeleccionarFila(cut, AsuntoPerdido);
        Task operacion;
        if (que == "respuesta")
        {
            await Escribir(cut, "En camino");
            operacion = Enviar(cut);
        }
        else
        {
            await EscribirNotaAsync(cut, "En camino");
            operacion = cut.Find(".composer-nota-interna .composer-acciones button").ClickAsync(new MouseEventArgs());
        }
        await PerderElAccesoAsync(cut, escenario);
        TextoRescatado(cut, que).Should().Be("En camino", "control: mientras no se sabe, se conserva");

        var error = Error.Crear("Prueba.NoValido", "No se puede.");
        object resultado = (que, acabaBien) switch
        {
            ("respuesta", true) => Result.Exito(),
            ("respuesta", false) => Result.Fallo(error),
            (_, true) => Result.Exito(Guid.NewGuid()),
            _ => Result.Fallo<Guid>(error),
        };
        await cut.InvokeAsync(() => retenida.SetResult(resultado));
        await operacion;

        cut.WaitForAssertion(() => TextoRescatado(cut, que).Should().Be(acabaBien ? null : "En camino"));
        cut.FindAll(".hilo-sin-acceso").Should().ContainSingle();
    }

    [Fact]
    public async Task Una_lista_pedida_antes_del_cierre_no_devuelve_la_fila_cerrada()
    {
        var (escenario, a, b, _) = TresConversaciones();
        var (cut, _) = Renderizar(escenario);
        await SeleccionarFila(cut, a.Asunto);
        var retenida = Retenida();
        object? antigua = null;
        escenario.Interceptar = p => p switch
        {
            ObtenerConversacionesQuery { TamanoPagina: > 1 } q when antigua is null => Retener(q),
            CambiarPrioridadConversacionCommand => Ya(Result.Fallo(ConversacionNoEncontrada)),
            _ => null,
        };
        Task<object?> Retener(ObtenerConversacionesQuery q)
        {
            antigua = escenario.Pagina(q);
            return retenida.Task;
        }
        var lista = InvocarPrivado(cut, "CargarListaAsync");
        cut.WaitForAssertion(() => antigua.Should().NotBeNull());
        await InvocarPrivado(cut, "CambiarPrioridadAsync", "Urgente");
        cut.WaitForAssertion(() => cut.FindAll(".hilo-sin-acceso").Should().ContainSingle());

        await cut.InvokeAsync(() => retenida.SetResult(antigua));
        await lista;

        ((ResultadoPaginado<ConversacionListaDto>)antigua!).Elementos.Should().Contain(c => c.Id == a.Id, "control: la respuesta antigua la traía");
        AsuntosVisibles(cut).Should().Contain(b.Asunto).And.NotContain(a.Asunto);
    }

    // ---------------------------------------------------------------- la página ya no está

    /// <summary>Cambiar la URL desde una página retirada movería la que la ha sustituido.</summary>
    [Theory]
    [InlineData("operacion")]
    [InlineData("nota")]
    [InlineData("relectura")]
    [InlineData("recarga")]
    public async Task Una_respuesta_que_llega_con_la_pagina_retirada_no_cambia_la_URL_ni_lee_nada(string que)
    {
        var (escenario, actual, _) = HiloAbierto();
        var (cut, mediador) = Renderizar(escenario);
        await SeleccionarFila(cut, AsuntoPerdido);
        var id = actual()!.Id;
        var retenida = Retenida();
        escenario.Interceptar = p => p is CambiarPrioridadConversacionCommand or CrearNotaInternaConversacionCommand or ObtenerConversacionPorIdQuery
            ? retenida.Task : null;
        if (que == "nota") await EscribirNotaAsync(cut, "Nota a medias");
        var enviadasAntes = mediador.Enviados.Count;
        var operacion = que switch
        {
            "operacion" => InvocarPrivado(cut, "CambiarPrioridadAsync", "Urgente"),
            "nota" => cut.Find(".composer-nota-interna .composer-acciones button").ClickAsync(new MouseEventArgs()),
            "relectura" => RecibirMensajeAsync(cut, Guid.NewGuid()),
            _ => InvocarPrivado(cut, "CargarDetalleAsync"),
        };
        cut.WaitForAssertion(() => mediador.Enviados.Skip(enviadasAntes)
            .Should().Contain(p => p is CambiarPrioridadConversacionCommand || p is CrearNotaInternaConversacionCommand || p is ObtenerConversacionPorIdQuery));
        var navegacion = Services.GetRequiredService<NavigationManager>();
        var url = navegacion.Uri;
        url.Should().Contain(id.ToString(), "control: la conversación está en la URL");

        await cut.InvokeAsync(async () => await cut.Instance.DisposeAsync());
        var enviadas = mediador.Enviados.Count;
        await cut.InvokeAsync(() => retenida.SetResult(que switch
        {
            "operacion" => Result.Fallo(ConversacionNoEncontrada),
            "nota" => Result.Fallo<Guid>(ConversacionNoEncontrada),
            _ => null,
        }));
        await operacion;

        navegacion.Uri.Should().Be(url);
        mediador.Enviados.Should().HaveCount(enviadas);
    }

    [Fact]
    public async Task Volver_a_pintar_la_pagina_no_relee_lo_que_ensenan_los_componentes_del_hilo()
    {
        var (escenario, _, _) = HiloAbierto();
        var (cut, mediador) = Renderizar(escenario);
        await SeleccionarFila(cut, AsuntoPerdido);
        var enviadas = mediador.Enviados.Count;

        cut.Render();
        cut.Render();

        mediador.Enviados.Should().HaveCount(enviadas);
    }
}
