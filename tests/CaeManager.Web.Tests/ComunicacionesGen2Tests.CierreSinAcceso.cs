using System.Reflection;
using Bunit;
using CaeManager.Application.Common;
using CaeManager.Application.Centros.Queries.ObtenerCentrosParaSelector;
using CaeManager.Application.Clientes.Queries.ObtenerClientePorId;
using CaeManager.Application.Comunicaciones.Commands.CambiarPrioridadConversacion;
using CaeManager.Application.Comunicaciones.Commands.CrearNotaInternaConversacion;
using CaeManager.Application.Comunicaciones.Commands.ResponderConversacion;
using CaeManager.Application.Comunicaciones.Queries.ObtenerConversacionPorId;
using CaeManager.Application.Comunicaciones.Queries.ObtenerConversaciones;
using CaeManager.Application.Comunicaciones.Queries.ObtenerMacros;
using CaeManager.Application.Comunicaciones.Queries.ObtenerMensajesBuzonPersonal;
using CaeManager.Application.Comunicaciones.Queries.ObtenerNotasInternasConversacion;
using CaeManager.Application.Comunicaciones.Queries.ObtenerRecordatorioPropuestoConversacion;
using CaeManager.Application.Reclamaciones.Queries.ObtenerReclamacionesEnviadas;
using CaeManager.Application.Telemetria.Commands.RegistrarTramoGestion;
using CaeManager.Application.TiposDocumento.Queries.ObtenerTiposDocumento;
using CaeManager.Domain.Common;
using CaeManager.Web.Components.DesignSystem;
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

    /// <summary>Con el campo vacío, deshacer o pegar lo cortado devuelve el texto del servidor: vaciarlo no lo convierte en propio.</summary>
    [Theory]
    [InlineData("plantilla")]
    [InlineData("formatos")]
    [InlineData("sugerencia")]
    public async Task Vaciar_la_respuesta_y_deshacer_no_convierte_el_texto_automatico_en_propio(string origen)
    {
        var (cut, escenario) = await AbrirConTextoAutomaticoAsync(origen);
        var automatico = cut.FindComponent<ComposerBar>().Instance.Texto;
        await Escribir(cut, string.Empty);
        cut.WaitForAssertion(() => cut.FindComponent<ComposerBar>().Instance.Texto.Should().BeNullOrEmpty());
        await Escribir(cut, automatico);

        await PerderElAccesoAsync(cut, escenario);

        TextoRescatado(cut, "respuesta").Should().BeNull();
        TextoDelAviso(cut).Should().Contain("incluía texto añadido automáticamente");
    }

    [Theory]
    [InlineData("plantilla")]
    [InlineData("formatos")]
    public async Task Tras_enviar_la_respuesta_con_texto_automatico_lo_que_se_escribe_despues_si_se_conserva(string origen)
    {
        var (cut, escenario) = await AbrirConTextoAutomaticoAsync(origen);
        await Enviar(cut);
        cut.WaitForAssertion(() => cut.FindComponent<ComposerBar>().Instance.Texto.Should().BeNullOrEmpty());
        await Escribir(cut, "Esto es solo mío");

        await PerderElAccesoAsync(cut, escenario);

        TextoRescatado(cut, "respuesta").Should().Be("Esto es solo mío");
        TextoDelAviso(cut).Should().NotContain("automáticamente");
    }

    [Fact]
    public async Task El_texto_automatico_de_una_conversacion_no_cuenta_para_la_siguiente()
    {
        var (cut, escenario) = await AbrirConTextoAutomaticoAsync("plantilla");
        var otra = Conversacion("Otra conversación", ClienteRefrielectric, "laura.gil@refrielectric.es");
        escenario.Conversaciones.Add(otra);
        escenario.Detalle = _ => DetalleDe(otra);
        await AbrirPorIdAsync(cut, otra);
        await Escribir(cut, "Esto es solo mío");

        await PerderElAccesoAsync(cut, escenario);

        TextoRescatado(cut, "respuesta").Should().Be("Esto es solo mío");
    }

    // ---------------------------------------------------------------- lo que la página deja de guardar

    private static readonly string[] ReferenciasDelHilo =
        ["_composerNota", "_notaFija", "_borradorDeRecordatorio", "_reparto", "_panelSugerencia", "_medidorTiempo"];

    [Theory]
    [InlineData("prioridad")]
    [InlineData("documentacion")]
    public async Task Al_cerrar_la_pagina_suelta_los_componentes_del_hilo_y_lo_que_tenian_sus_formularios(string formulario)
    {
        var (cut, escenario, _, id) = await AbrirConTodosLosComponentesAsync(formulario);
        escenario.Interceptar = p => RespuestaDeComponente(p, id, formulario)
            ?? (formulario == "prioridad" ? CentrosPorCliente(p) : InterceptarDocumento(p));
        var conAcceso = escenario.Interceptar;
        if (formulario == "prioridad")
        {
            await AccionarAsync(cut, formulario);
            cut.WaitForAssertion(() => CampoPrivado<string>(cut, "_asuntoPrioridad").Should().NotBeEmpty("control: el borrador está cargado"));
        }
        else
        {
            await AbrirYRellenarModalDocumentoAsync(cut);
            FijarCampoPrivado(cut, "_comentariosDocumentoFormulario", "Lo dice Carmen.");
        }
        foreach (var referencia in ReferenciasDelHilo.Where(r => r != "_medidorTiempo"))
            CampoPrivado<object?>(cut, referencia).Should().NotBeNull($"control: {referencia} está montado");

        await PerderElAccesoAsync(cut, escenario);

        foreach (var referencia in ReferenciasDelHilo)
            CampoPrivado<object?>(cut, referencia).Should().BeNull($"{referencia} guarda lo que recibió de la conversación");
        foreach (var texto in new[] { "_destinatarioPrioridad", "_asuntoPrioridad", "_cuerpoPrioridad", "_tipoDocumentoIdFormulario",
                     "_empresaDocumentoIdFormulario", "_trabajadorDocumentoIdFormulario", "_fechaEmisionDocumentoFormulario", "_comentariosDocumentoFormulario" })
            CampoPrivado<string>(cut, texto).Should().BeEmpty($"{texto} es de la conversación cerrada");
        CampoPrivado<object?>(cut, "_borradorPrioridad").Should().BeNull();
        CampoPrivado<Guid>(cut, "_adjuntoParaActualizarDocumentoId").Should().BeEmpty();

        escenario.Interceptar = conAcceso;
        await AbrirPorIdAsync(cut, escenario.Conversaciones.Single(c => c.Id == id));
        CampoPrivado<object?>(cut, "_composerNota").Should().NotBeNull("al volver a montarse, la página recupera la referencia");
    }

    // ---------------------------------------------------------------- tras una recarga que falló

    /// <summary>La recarga trae otro Cliente empresarial y su contexto no se puede leer: el hilo se retira y queda «Reintentar».</summary>
    private async Task<(IRenderedComponent<Bandeja> Cut, Escenario Escenario, ConversacionListaDto A, ConversacionListaDto B)> AbrirYFallarLaRecargaAsync(
        string? borrador = null)
    {
        var (escenario, a, b, _) = TresConversaciones();
        var (cut, _) = Renderizar(escenario);
        await SeleccionarFila(cut, a.Asunto);
        cut.WaitForAssertion(() => TituloAbierto(cut).Should().Be(a.Asunto));
        if (borrador == "respuesta") await Escribir(cut, "A medias");
        if (borrador == "nota") await EscribirNotaAsync(cut, "A medias");
        escenario.Detalle = id => id == a.Id
            ? DetalleDe(a) with { ClienteId = ClienteEbro.Id, ClienteRazonSocial = ClienteEbro.RazonSocial }
            : DetalleDe(escenario.Conversaciones.Single(c => c.Id == id));
        escenario.Interceptar = p => p is ObtenerCentrosParaSelectorQuery { ClienteId: var deCentros } && deCentros == ClienteEbro.Id
                || p is ObtenerClientePorIdQuery { Id: var deFicha } && deFicha == ClienteEbro.Id
            ? Task.FromException<object?>(new InvalidOperationException("boom")) : null;

        await RecargarElHiloAsync(cut);

        cut.WaitForAssertion(() => cut.Find(".bandeja-centro .estado-vacio h3").TextContent.Trim().Should().Be("No pudimos abrir la conversación"));
        CampoPrivado<object?>(cut, "_detalle").Should().BeNull("control: la recarga fallida retiró el hilo");
        return (cut, escenario, a, b);
    }

    [Theory]
    [InlineData("respuesta")]
    [InlineData("nota")]
    public async Task Con_el_hilo_retirado_por_una_recarga_fallida_abrir_otra_conversacion_pregunta_por_lo_escrito(string borrador)
    {
        var (cut, _, _, b) = await AbrirYFallarLaRecargaAsync(borrador);

        var seleccion = InvocarPrivado(cut, "SeleccionarConversacionAsync", b.Id);

        cut.WaitForAssertion(() => cut.FindAll(".modal-pie button").Should().Contain(x => x.TextContent.Trim() == "Salir y descartar"));
        seleccion.IsCompleted.Should().BeFalse();
        await cut.PulsarEnElAvisoAsync("Salir y descartar");
        await seleccion;
        cut.WaitForAssertion(() => TituloAbierto(cut).Should().Be(b.Asunto));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("respuesta")]
    [InlineData("nota")]
    public async Task Si_el_reintento_tras_una_recarga_fallida_ya_no_alcanza_la_conversacion_se_dice_y_se_retira_su_fila(string? borrador)
    {
        var (cut, escenario, a, b) = await AbrirYFallarLaRecargaAsync(borrador);
        escenario.Interceptar = p => p is ObtenerConversacionPorIdQuery ? Ya(null) : null;

        await RecargarElHiloAsync(cut);

        cut.WaitForAssertion(() => cut.FindAll(".hilo-sin-acceso").Should().ContainSingle());
        AsuntosVisibles(cut).Should().Contain(b.Asunto).And.NotContain(a.Asunto);
        if (borrador is not null) TextoRescatado(cut, borrador).Should().Be("A medias");
    }

    /// <summary>El recordatorio propuesto abierto con texto a medias, y la recarga que retira el hilo.</summary>
    private async Task<(IRenderedComponent<Bandeja> Cut, Escenario Escenario, ConversacionListaDto A, ConversacionListaDto B)>
        FallarLaRecargaConElRecordatorioAMediasAsync(bool siguePropuesto = true)
    {
        var (escenario, a, b, _) = TresConversaciones();
        FijarVersion(escenario);
        var propuesto = true;
        var propuestaId = Guid.NewGuid();
        object? Propuesta(object p) => propuesto && p is ObtenerRecordatorioPropuestoConversacionQuery q && q.ConversacionId == a.Id
            ? new RecordatorioPropuestoDto(propuestaId, new DateTime(2026, 10, 16, 8, 0, 0, DateTimeKind.Utc),
                new DateTime(2026, 10, 20, 5, 0, 0, DateTimeKind.Utc), escenario.Detalle(a.Id)!.Version, "cae@mnorte.example")
            : null;
        escenario.Interceptar = p => p is ObtenerRecordatorioPropuestoConversacionQuery ? Ya(Propuesta(p)) : null;
        var (cut, _) = Renderizar(escenario);
        await SeleccionarFila(cut, a.Asunto);
        cut.WaitForAssertion(() => cut.FindAll(".recordatorio-propuesto").Should().ContainSingle());
        await cut.FindComponent<RecordatorioPropuesto>().FindAll("button").Single(x => x.TextContent.Trim() == "Revisar").ClickAsync(new MouseEventArgs());
        await cut.FindComponent<RecordatorioPropuesto>().Find("textarea").InputAsync(new ChangeEventArgs { Value = "Texto a medias." });

        var detalle = escenario.Detalle;
        escenario.Detalle = id => id == a.Id
            ? detalle(id)! with { ClienteId = ClienteEbro.Id, ClienteRazonSocial = ClienteEbro.RazonSocial } : detalle(id);
        escenario.Interceptar = p => p switch
        {
            ObtenerRecordatorioPropuestoConversacionQuery => Ya(Propuesta(p)),
            ObtenerClientePorIdQuery { Id: var ficha } when ficha == ClienteEbro.Id => Task.FromException<object?>(new InvalidOperationException("boom")),
            _ => null
        };
        await RecargarElHiloAsync(cut);
        cut.WaitForAssertion(() => cut.Find(".bandeja-centro .estado-vacio h3").TextContent.Trim().Should().Be("No pudimos abrir la conversación"));
        cut.FindComponents<RecordatorioPropuesto>().Should().BeEmpty("control: el hilo se ha retirado con el recordatorio dentro");

        propuesto = siguePropuesto;
        escenario.Interceptar = p => p switch
        {
            ObtenerRecordatorioPropuestoConversacionQuery => Ya(Propuesta(p)),
            ObtenerClientePorIdQuery { Id: var ficha } when ficha == ClienteEbro.Id => Ya(FichaDeEbro()),
            _ => null
        };
        return (cut, escenario, a, b);
    }

    /// <summary>Lo pintado, que es lo que ve el navegador al cerrar la pestaña, y no lo que la página respondería ahora.</summary>
    private static bool AvisaAlCerrarLaPestana(IRenderedComponent<Bandeja> cut) =>
        cut.FindComponents<Microsoft.AspNetCore.Components.Routing.NavigationLock>().Any(l => l.Instance.ConfirmExternalNavigation);

    /// <summary>Con el recordatorio abierto y editado, abrir otra conversación (también con j o Intro) pregunta antes.</summary>
    [Fact]
    public async Task Abrir_otra_conversacion_con_el_recordatorio_editado_pregunta_antes()
    {
        var (escenario, a, b, _) = TresConversaciones();
        FijarVersion(escenario);
        escenario.Interceptar = p => p is ObtenerRecordatorioPropuestoConversacionQuery q && q.ConversacionId == a.Id
            ? Ya(new RecordatorioPropuestoDto(Guid.NewGuid(), new DateTime(2026, 10, 16, 8, 0, 0, DateTimeKind.Utc),
                new DateTime(2026, 10, 20, 5, 0, 0, DateTimeKind.Utc), escenario.Detalle(a.Id)!.Version, "cae@mnorte.example"))
            : null;
        var (cut, _) = Renderizar(escenario);
        await SeleccionarFila(cut, a.Asunto);
        cut.WaitForAssertion(() => cut.FindAll(".recordatorio-propuesto").Should().ContainSingle());
        await cut.FindComponent<RecordatorioPropuesto>().FindAll("button").Single(x => x.TextContent.Trim() == "Revisar").ClickAsync(new MouseEventArgs());
        HayCambiosEnLaPagina(cut).Should().BeFalse("control: abierto y sin editar");
        await cut.FindComponent<RecordatorioPropuesto>().Find("textarea").InputAsync(new ChangeEventArgs { Value = "Texto a medias." });

        var seleccion = InvocarPrivado(cut, "SeleccionarConversacionAsync", b.Id);
        cut.WaitForAssertion(() => cut.FindAll(".modal-pie button").Should().Contain(x => x.TextContent.Trim() == "Salir y descartar"));
        TituloAbierto(cut).Should().Be(a.Asunto);
        await cut.PulsarEnElAvisoAsync("Salir y descartar");
        await seleccion;

        cut.WaitForAssertion(() => TituloAbierto(cut).Should().Be(b.Asunto));
        HayCambiosEnLaPagina(cut).Should().BeFalse();
    }

    private static bool HayCambiosEnLaPagina(IRenderedComponent<Bandeja> cut) =>
        (bool)typeof(Bandeja).GetProperty("HayCambiosSinGuardar", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(cut.Instance)!;

    /// <summary>
    /// La conversación cambia de Cliente empresarial y su ficha no se puede leer: el hilo se retira. Al reintentar, el recordatorio
    /// vuelve abierto con lo escrito, y pide confirmar el destinatario de ahora antes de aprobar.
    /// </summary>
    [Fact]
    public async Task El_texto_del_recordatorio_sobrevive_a_una_recarga_fallida_y_se_recupera_al_reintentar()
    {
        var (cut, escenario, _, _) = await FallarLaRecargaConElRecordatorioAMediasAsync();
        HayCambiosEnLaPagina(cut).Should().BeTrue("salir ahora perdería lo escrito");
        AvisaAlCerrarLaPestana(cut).Should().BeTrue();

        // Otra recarga que lo recupera y otra que vuelve a fallar: lo escrito sigue siendo de la página.
        var recupera = escenario.Interceptar;
        await RecargarElHiloAsync(cut);
        cut.WaitForAssertion(() => cut.FindComponents<RecordatorioPropuesto>().Should().ContainSingle());
        escenario.Interceptar = p => p is ObtenerClientePorIdQuery { Id: var ficha } && ficha == ClienteRefrielectric.Id
            ? Task.FromException<object?>(new InvalidOperationException("boom")) : recupera!(p);
        var detalle = escenario.Detalle;
        escenario.Detalle = id => detalle(id) is { } leido ? leido with { ClienteId = ClienteRefrielectric.Id, ClienteRazonSocial = ClienteRefrielectric.RazonSocial } : null;
        await RecargarElHiloAsync(cut);
        cut.WaitForAssertion(() => cut.FindComponents<RecordatorioPropuesto>().Should().BeEmpty("control: el hilo se ha vuelto a retirar"));
        HayCambiosEnLaPagina(cut).Should().BeTrue();
        escenario.Interceptar = recupera;
        escenario.Detalle = detalle;

        await RecargarElHiloAsync(cut);

        cut.WaitForAssertion(() => cut.FindComponent<RecordatorioPropuesto>()
            .FindComponent<CaeManager.Web.Components.DesignSystem.CampoTextarea>().Instance.Valor.Should().Be("Texto a medias."));
        var recordatorio = cut.FindComponent<RecordatorioPropuesto>();
        recordatorio.Instance.HayCambiosSinGuardar.Should().BeTrue();
        recordatorio.FindAll(".drawer-pie button").Single(x => x.TextContent.Trim() == "Aprobar y enviar")
            .HasAttribute("disabled").Should().BeTrue("pudo cambiar mientras no se veía");
    }

    /// <summary>Si al reintentar ya no hay recordatorio que aprobar, se dice, y la página deja de preguntar por ese texto.</summary>
    [Fact]
    public async Task El_texto_retenido_de_un_recordatorio_ya_resuelto_se_suelta_diciendolo()
    {
        var (cut, escenario, _, _) = await FallarLaRecargaConElRecordatorioAMediasAsync(siguePropuesto: false);
        var consulta = new TaskCompletionSource<object?>();
        var recupera = escenario.Interceptar;
        escenario.Interceptar = p => p is ObtenerRecordatorioPropuestoConversacionQuery ? consulta.Task : recupera!(p);

        await RecargarElHiloAsync(cut);
        cut.WaitForAssertion(() => cut.FindComponents<RecordatorioPropuesto>().Should().ContainSingle());
        AvisaAlCerrarLaPestana(cut).Should().BeTrue("control: aún no se sabe si sigue propuesto");
        await cut.InvokeAsync(() => consulta.SetResult(null));

        cut.WaitForAssertion(() => HayCambiosEnLaPagina(cut).Should().BeFalse());
        cut.WaitForAssertion(() => AvisaAlCerrarLaPestana(cut).Should().BeFalse("la página se ha vuelto a pintar sin nada que perder"));
        cut.FindAll(".recordatorio-propuesto").Should().BeEmpty();
        Services.GetRequiredService<ToastService>().Mensajes.Should().Contain(m => m.Mensaje.Contains("recordatorio"));
    }

    /// <summary>Abrir otra conversación pregunta por el texto retenido; descartado, no vuelve al regresar a la suya.</summary>
    [Fact]
    public async Task Descartar_el_texto_retenido_del_recordatorio_al_salir_no_lo_recupera_al_volver()
    {
        var (cut, _, a, b) = await FallarLaRecargaConElRecordatorioAMediasAsync();

        var seleccion = InvocarPrivado(cut, "SeleccionarConversacionAsync", b.Id);
        cut.WaitForAssertion(() => cut.FindAll(".modal-pie button").Should().Contain(x => x.TextContent.Trim() == "Salir y descartar"));
        await cut.PulsarEnElAvisoAsync("Salir y descartar");
        await seleccion;
        cut.WaitForAssertion(() => TituloAbierto(cut).Should().Be(b.Asunto));
        HayCambiosEnLaPagina(cut).Should().BeFalse();

        await InvocarPrivado(cut, "SeleccionarConversacionAsync", a.Id);

        cut.WaitForAssertion(() => cut.FindAll(".recordatorio-propuesto").Should().ContainSingle());
        cut.FindComponent<RecordatorioPropuesto>().Instance.HayCambiosSinGuardar.Should().BeFalse();
    }
    /// <summary>
    /// Con la nota fija en edición, el hilo sigue pintado sin su contexto tras una recarga fallida. Al terminar esa edición se retira sin
    /// que haya otra carga: la nota interna a medias, también lo escrito después del fallo, tiene que llegar al reintento.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Terminar_la_nota_fija_tras_una_recarga_fallida_no_pierde_la_nota_interna(bool conAcceso)
    {
        var conversacion = Conversacion(AsuntoPerdido, ClienteRefrielectric);
        var escenario = new Escenario { Detalle = _ => DetalleDe(conversacion), NotaContacto = NotaDeCarmen() };
        escenario.Conversaciones.Add(conversacion);
        var (cut, _) = Renderizar(escenario);
        await SeleccionarFila(cut, AsuntoPerdido);
        cut.WaitForAssertion(() => cut.FindAll(".nota-fija").Should().ContainSingle());
        await Boton(cut, ".nota-fija button", "Editar").ClickAsync(new MouseEventArgs());
        await EscribirNotaAsync(cut, "Antes");
        escenario.Detalle = _ => DetalleDe(conversacion) with { ClienteId = ClienteEbro.Id, ClienteRazonSocial = ClienteEbro.RazonSocial };
        escenario.Interceptar = p => p is ObtenerClientePorIdQuery { Id: var deFicha } && deFicha == ClienteEbro.Id
            ? Task.FromException<object?>(new InvalidOperationException("boom")) : null;
        await RecargarElHiloAsync(cut);
        cut.FindAll(".nota-fija-area").Should().ContainSingle("control: la nota fija en edición mantiene el hilo");
        await EscribirNotaAsync(cut, "A medias");

        await Boton(cut, ".nota-fija button", "Cancelar").ClickAsync(new MouseEventArgs());
        cut.WaitForAssertion(() => cut.Find(".bandeja-centro .estado-vacio h3").TextContent.Trim().Should().Be("No pudimos abrir la conversación"));

        escenario.Interceptar = p => p is ObtenerConversacionPorIdQuery && !conAcceso ? Ya(null) : null;
        await RecargarElHiloAsync(cut);

        if (conAcceso)
            cut.WaitForAssertion(() => cut.FindComponent<ComposerNotaInterna>().Instance.TextoSinGuardar.Should().Be("A medias"));
        else
            cut.WaitForAssertion(() => TextoRescatado(cut, "nota").Should().Be("A medias"));
    }

    /// <summary>El servidor dio el detalle, pero la apertura falló antes de pintar el hilo: el reintento denegado no anuncia una pérdida.</summary>
    [Theory]
    [InlineData("notas")]
    [InlineData("contexto")]
    public async Task Un_enlace_cuya_primera_carga_fallo_no_dice_que_se_ha_perdido_el_acceso(string queFalla)
    {
        var conversacion = Conversacion(AsuntoPerdido, ClienteRefrielectric);
        var escenario = new Escenario { Detalle = _ => DetalleDe(conversacion) };
        escenario.Interceptar = p => (queFalla == "notas" ? p is ObtenerNotasInternasConversacionQuery : p is ObtenerClientePorIdQuery)
            ? Task.FromException<object?>(new InvalidOperationException("boom")) : null;
        var (cut, _) = Renderizar(escenario, $"comunicaciones?conversacion={conversacion.Id}");
        cut.WaitForAssertion(() => cut.Find(".bandeja-centro .estado-vacio h3").TextContent.Trim().Should().Be("No pudimos abrir la conversación"));

        escenario.Interceptar = p => p is ObtenerConversacionPorIdQuery ? Ya(null) : null;
        await RecargarElHiloAsync(cut);

        cut.FindAll(".hilo-sin-acceso").Should().BeEmpty();
        CampoPrivado<Guid?>(cut, "_conversacionSeleccionadaId").Should().BeNull("control: el enlace se ignora en silencio");
    }

    /// <summary>La segunda lectura sustituye a la primera carga del enlace, que aún esperaba el contexto: el hilo no llegó a verse.</summary>
    [Fact]
    public async Task Un_enlace_que_pierde_el_acceso_durante_su_primera_carga_no_lo_anuncia()
    {
        var conversacion = Conversacion(AsuntoPerdido, ClienteRefrielectric);
        var escenario = new Escenario { Detalle = _ => DetalleDe(conversacion) };
        var ficha = Retenida();
        escenario.Interceptar = p => p is ObtenerClientePorIdQuery ? ficha.Task : null;
        var (cut, _) = Renderizar(escenario, $"comunicaciones?conversacion={conversacion.Id}");
        cut.WaitForAssertion(() => CampoPrivado<object?>(cut, "_detalle").Should().NotBeNull("control: el detalle llegó y falta el contexto"));

        escenario.Interceptar = p => p is ObtenerConversacionPorIdQuery ? Ya(null) : null;
        await RecargarElHiloAsync(cut);

        cut.FindAll(".hilo-sin-acceso").Should().BeEmpty();
        CampoPrivado<Guid?>(cut, "_conversacionSeleccionadaId").Should().BeNull();
    }

    /// <summary>
    /// Reabierta la misma Conversación, una carga que falla la muestra igualmente porque conserva el contexto anterior. Lo escrito ahí
    /// cuenta como en cualquier otra apertura.
    /// </summary>
    [Fact]
    public async Task Una_conversacion_reabierta_que_se_muestra_con_el_contexto_anterior_no_se_cierra_en_silencio()
    {
        var conversacion = Conversacion(AsuntoPerdido, ClienteRefrielectric);
        var escenario = new Escenario { Detalle = _ => DetalleDe(conversacion) };
        escenario.Conversaciones.Add(conversacion);
        var (cut, _) = Renderizar(escenario);
        await SeleccionarFila(cut, AsuntoPerdido);
        cut.WaitForAssertion(() => TituloAbierto(cut).Should().Be(AsuntoPerdido));
        await InvocarPrivado(cut, "VolverABandejaAsync");
        escenario.Interceptar = p => p is ObtenerTiposDocumentoQuery ? Task.FromException<object?>(new InvalidOperationException("boom")) : null;
        await AbrirPorIdAsync(cut, conversacion);
        CampoPrivado<bool>(cut, "_errorDetalle").Should().BeTrue("control: la carga falló y el hilo se ve con el contexto anterior");
        await EscribirNotaAsync(cut, "A medias");
        escenario.Detalle = _ => DetalleDe(conversacion) with { ClienteId = ClienteEbro.Id, ClienteRazonSocial = ClienteEbro.RazonSocial };
        escenario.Interceptar = p => p is ObtenerClientePorIdQuery { Id: var deFicha } && deFicha == ClienteEbro.Id
            ? Task.FromException<object?>(new InvalidOperationException("boom")) : null;
        await RecargarElHiloAsync(cut);
        CampoPrivado<object?>(cut, "_detalle").Should().BeNull("control: la segunda recarga fallida retiró el hilo");

        escenario.Interceptar = p => p is ObtenerConversacionPorIdQuery ? Ya(null) : null;
        await RecargarElHiloAsync(cut);

        cut.WaitForAssertion(() => cut.FindAll(".hilo-sin-acceso").Should().ContainSingle());
        TextoRescatado(cut, "nota").Should().Be("A medias");
    }

    /// <summary>
    /// Blazor Server puede avisar de un pintado anterior entre el fin de la edición de la nota fija y el pintado que retira el hilo. Se
    /// reproduce el orden a mano, sin repintar entre medias: ese aviso no puede borrar la copia de la nota interna.
    /// </summary>
    [Fact]
    public async Task El_aviso_de_un_pintado_anterior_no_borra_la_nota_interna_que_se_acaba_de_conservar()
    {
        var conversacion = Conversacion(AsuntoPerdido, ClienteRefrielectric);
        var escenario = new Escenario { Detalle = _ => DetalleDe(conversacion), NotaContacto = NotaDeCarmen() };
        escenario.Conversaciones.Add(conversacion);
        var (cut, _) = Renderizar(escenario);
        await SeleccionarFila(cut, AsuntoPerdido);
        cut.WaitForAssertion(() => cut.FindAll(".nota-fija").Should().ContainSingle());
        await Boton(cut, ".nota-fija button", "Editar").ClickAsync(new MouseEventArgs());
        await EscribirNotaAsync(cut, "A medias");
        escenario.Detalle = _ => DetalleDe(conversacion) with { ClienteId = ClienteEbro.Id, ClienteRazonSocial = ClienteEbro.RazonSocial };
        escenario.Interceptar = p => p is ObtenerClientePorIdQuery { Id: var deFicha } && deFicha == ClienteEbro.Id
            ? Task.FromException<object?>(new InvalidOperationException("boom")) : null;
        await RecargarElHiloAsync(cut);
        var notaFija = cut.FindComponent<NotaFijaContacto>().Instance;
        const BindingFlags privado = BindingFlags.Instance | BindingFlags.NonPublic;

        await cut.InvokeAsync(async () =>
        {
            typeof(NotaFijaContacto).GetField("_editando", privado)!.SetValue(notaFija, false);
            typeof(Bandeja).GetMethod("AlCambiarNotaFija", privado)!.Invoke(cut.Instance, null);
            CampoPrivado<ComposerNotaInterna>(cut, "_composerNota").Montado.Should().BeTrue("control: el editor aún no se ha retirado");
            await (Task)typeof(Bandeja).GetMethod("OnAfterRenderAsync", privado)!.Invoke(cut.Instance, [false])!;
        });
        cut.Render();
        cut.FindComponents<ComposerNotaInterna>().Should().BeEmpty("control: el pintado siguiente retira el hilo");

        escenario.Interceptar = _ => null;
        await RecargarElHiloAsync(cut);

        cut.WaitForAssertion(() => cut.FindComponent<ComposerNotaInterna>().Instance.TextoSinGuardar.Should().Be("A medias"));
    }

    /// <summary>
    /// El pintado que retira el editor de A se aplaza y la persona sigue escribiendo en él cuando ya está abierta B. Se reproduce
    /// cambiando la selección sin repintar: el editor de A sigue en pantalla y recibe el texto.
    /// </summary>
    [Fact]
    public async Task Lo_que_se_escribe_en_el_editor_de_la_conversacion_anterior_no_llega_a_la_nueva()
    {
        var (escenario, a, b, _) = TresConversaciones();
        var (cut, _) = Renderizar(escenario);
        await SeleccionarFila(cut, a.Asunto);
        var editorDeA = cut.FindComponent<ComposerNotaInterna>().Instance;
        FijarCampoPrivado(cut, "_conversacionSeleccionadaId", (Guid?)b.Id);
        await cut.InvokeAsync(() => typeof(Bandeja).GetMethod("CambiarApertura", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(cut.Instance, null));
        FijarCampoPrivado(cut, "_detalle", DetalleDe(b));
        FijarCampoPrivado(cut, "_cargandoDetalle", true);
        // Sin pasar por su evento, que repinta la página y lo retira.
        EscribirSinRepintar(editorDeA, "Solo para A");
        editorDeA.Montado.Should().BeTrue("control: su retirada sigue aplazada");
        ((bool)typeof(Bandeja).GetProperty("HayCambiosSinGuardar", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(cut.Instance)!)
            .Should().BeTrue("salir mientras el editor de A sigue con texto se pregunta");

        await EscribirNotaAsync(cut, "Solo para A, y algo más");

        editorDeA.TextoSinGuardar.Should().Be("Solo para A, y algo más", "control: el editor de A recibió el texto");
        CampoPrivado<string?>(cut, "_notaAntesDeLaCarga").Should().BeNull();
        await RecargarElHiloAsync(cut);
        cut.WaitForAssertion(() => TituloAbierto(cut).Should().Be(b.Asunto));
        cut.FindComponent<ComposerNotaInterna>().Instance.TextoSinGuardar.Should().BeEmpty();
    }

    private static void EscribirSinRepintar(ComposerNotaInterna editor, string texto) =>
        typeof(ComposerNotaInterna).GetField("_texto", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(editor, texto);

    /// <summary>
    /// Se sale de A y se vuelve a A sin que Blazor llegue a pintar entre medias: el editor de la primera apertura sigue en pantalla y lo
    /// que se escribe en él es de A. Pasa al editor nuevo, y si el antiguo llega a guardarlo deja de ser una nota a medias.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Lo_que_se_escribe_en_el_editor_antiguo_tras_volver_a_la_misma_conversacion_pasa_al_nuevo(bool seGuarda)
    {
        var (escenario, a, _, _) = TresConversaciones();
        var (cut, _) = Renderizar(escenario);
        await SeleccionarFila(cut, a.Asunto);
        var antiguo = cut.FindComponent<ComposerNotaInterna>().Instance;
        var alGuardarElAntiguo = antiguo.OnNotaCreada;
        await cut.InvokeAsync(() => typeof(Bandeja).GetMethod("CambiarApertura", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(cut.Instance, null));
        EscribirSinRepintar(antiguo, "Escrita al volver");
        antiguo.Montado.Should().BeTrue("control: su retirada sigue aplazada");

        await RecargarElHiloAsync(cut);

        cut.FindComponent<ComposerNotaInterna>().Instance.Should().NotBeSameAs(antiguo, "control: es otro editor");
        cut.FindComponent<ComposerNotaInterna>().Instance.TextoSinGuardar.Should().Be("Escrita al volver");
        if (!seGuarda) return;

        await cut.InvokeAsync(() => alGuardarElAntiguo.InvokeAsync("Escrita al volver"));

        cut.FindComponent<ComposerNotaInterna>().Instance.TextoSinGuardar.Should().BeEmpty("la guardó el editor del que venía");
    }

    /// <summary>Abre A, sale y vuelve sin que Blazor pinte entre medias, y escribe en el editor de la primera apertura.</summary>
    private async Task<(IRenderedComponent<Bandeja> Cut, Escenario Escenario, ComposerNotaInterna Antiguo, EventCallback<string> AlGuardarElAntiguo)>
        VolverSinPintarYEscribirAsync(string nota)
    {
        var (escenario, a, _, _) = TresConversaciones();
        var (cut, _) = Renderizar(escenario);
        await SeleccionarFila(cut, a.Asunto);
        var antiguo = cut.FindComponent<ComposerNotaInterna>().Instance;
        var alGuardarElAntiguo = antiguo.OnNotaCreada;
        await cut.InvokeAsync(() => typeof(Bandeja).GetMethod("CambiarApertura", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(cut.Instance, null));
        EscribirSinRepintar(antiguo, nota);
        return (cut, escenario, antiguo, alGuardarElAntiguo);
    }

    /// <summary>El editor antiguo guarda «X» y sigue con «Y»; en el nuevo la persona vuelve a escribir «X»: es otra nota.</summary>
    [Fact]
    public async Task Un_guardado_del_editor_antiguo_no_borra_lo_que_se_ha_escrito_en_el_nuevo_con_el_mismo_texto()
    {
        var (cut, _, _, alGuardarElAntiguo) = await VolverSinPintarYEscribirAsync("Y");
        await RecargarElHiloAsync(cut);
        cut.FindComponent<ComposerNotaInterna>().Instance.TextoSinGuardar.Should().Be("Y", "control: el nuevo la hereda");

        await EscribirNotaAsync(cut, "X");
        await cut.InvokeAsync(() => alGuardarElAntiguo.InvokeAsync("X"));

        cut.FindComponent<ComposerNotaInterna>().Instance.TextoSinGuardar.Should().Be("X");
    }

    [Fact]
    public async Task La_nota_heredada_que_acaba_guardada_tras_el_cierre_se_retira_del_aviso()
    {
        var (cut, escenario, _, alGuardarElAntiguo) = await VolverSinPintarYEscribirAsync("Escrita al volver");
        await RecargarElHiloAsync(cut);
        await PerderElAccesoAsync(cut, escenario);
        TextoRescatado(cut, "nota").Should().Be("Escrita al volver", "control: aún no se sabe si se ha guardado");

        await cut.InvokeAsync(() => alGuardarElAntiguo.InvokeAsync("Escrita al volver"));

        TextoRescatado(cut, "nota").Should().BeNull();
    }

    /// <summary>El editor antiguo guarda «X» y sigue con «Y», que es lo que rescata el aviso; ahí la persona vuelve a escribir «X».</summary>
    [Fact]
    public async Task Un_guardado_anterior_al_cierre_no_borra_lo_que_se_ha_reescrito_en_el_aviso_con_el_mismo_texto()
    {
        var (cut, escenario, _, alGuardarElAntiguo) = await VolverSinPintarYEscribirAsync("Y");
        await RecargarElHiloAsync(cut);
        await PerderElAccesoAsync(cut, escenario);
        TextoRescatado(cut, "nota").Should().Be("Y", "control: es la que heredó el editor nuevo");
        await cut.Find(".hilo-sin-acceso-nota textarea").InputAsync("X");

        await cut.InvokeAsync(() => alGuardarElAntiguo.InvokeAsync("X"));

        ValorEnElAviso(cut, "nota").Should().Be("X");
    }

    /// <summary>Lo que vale el campo del aviso: en el DOM sigue el texto con el que se pintó, no lo tecleado después.</summary>
    private static string ValorEnElAviso(IRenderedComponent<Bandeja> cut, string clase)
    {
        var id = cut.Find($".hilo-sin-acceso-{clase} textarea").Id;
        return cut.FindComponents<CampoTextarea>().Single(c => c.Find("textarea").Id == id).Instance.Valor;
    }

    /// <summary>La carga de la vuelta falla en vez de denegarse: la nota espera al reintento y abandonarla se pregunta.</summary>
    [Fact]
    public async Task Si_al_volver_falla_la_carga_antes_de_pintar_el_hilo_abandonar_la_nota_escrita_se_pregunta()
    {
        var (cut, escenario, _, _) = await VolverSinPintarYEscribirAsync("Escrita al volver");
        // Salir de verdad retira el detalle; con él en memoria, la carga fallida volvería a pintar el hilo y su editor.
        FijarCampoPrivado(cut, "_detalle", null);
        escenario.Interceptar = p => p is ObtenerConversacionPorIdQuery ? Task.FromException<object?>(new InvalidOperationException("boom")) : null;

        await InvocarPrivado(cut, "CargarDetalleAsync");

        cut.FindComponents<ComposerNotaInterna>().Should().BeEmpty("control: el hilo no se ha llegado a pintar");
        CampoPrivado<bool>(cut, "_hiloPintadoEnEstaApertura").Should().BeFalse("control: esta apertura no se ha visto");
        PreguntaPorRespuestaONota(cut).Should().BeTrue();
    }

    [Fact]
    public async Task Si_al_volver_se_deniega_antes_de_pintar_el_hilo_la_nota_escrita_se_conserva()
    {
        var (cut, escenario, _, _) = await VolverSinPintarYEscribirAsync("Escrita al volver");
        CampoPrivado<bool>(cut, "_hiloPintadoEnEstaApertura").Should().BeFalse("control: esta apertura no se ha visto");
        escenario.Interceptar = p => p is ObtenerConversacionPorIdQuery ? Ya(null) : null;

        await InvocarPrivado(cut, "CargarDetalleAsync");

        cut.WaitForAssertion(() => cut.FindAll(".hilo-sin-acceso").Should().ContainSingle());
        TextoRescatado(cut, "nota").Should().Be("Escrita al volver");
    }

    /// <summary>La carga ya ha terminado y falta el pintado que cambia de editor: lo escrito en el antiguo pasa al nuevo.</summary>
    [Fact]
    public async Task Lo_escrito_en_el_editor_antiguo_con_la_carga_terminada_y_sin_pintar_pasa_al_nuevo()
    {
        var (cut, _, antiguo, _) = await VolverSinPintarYEscribirAsync("Última hora");
        const BindingFlags privado = BindingFlags.Instance | BindingFlags.NonPublic;

        await cut.InvokeAsync(async () =>
        {
            typeof(Bandeja).GetMethod("AlCambiarNotaInterna", privado)!.Invoke(cut.Instance, null);
            await (Task)typeof(Bandeja).GetMethod("OnAfterRenderAsync", privado)!.Invoke(cut.Instance, [false])!;
        });
        antiguo.Montado.Should().BeTrue("control: su retirada sigue aplazada");
        cut.Render();

        var nuevo = cut.FindComponent<ComposerNotaInterna>().Instance;
        nuevo.Should().NotBeSameAs(antiguo, "control: es otro editor");
        nuevo.TextoSinGuardar.Should().Be("Última hora");
    }

    /// <summary>
    /// La recarga que falla ya ha conservado la nota y retirado el detalle, pero el editor sigue en pantalla: lo que se escribe o se
    /// borra ahí es lo que vale.
    /// </summary>
    [Theory]
    [InlineData("Final")]
    [InlineData("")]
    public async Task La_nota_conservada_sigue_al_editor_hasta_que_se_retira(string final)
    {
        var (escenario, a, _, _) = TresConversaciones();
        var (cut, _) = Renderizar(escenario);
        await SeleccionarFila(cut, a.Asunto);
        await EscribirNotaAsync(cut, "Inicial");
        await cut.InvokeAsync(() => typeof(Bandeja).GetMethod("GuardarNotaAntesDeDesmontar", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(cut.Instance, null));
        CampoPrivado<string?>(cut, "_notaAntesDeLaCarga").Should().Be("Inicial", "control: la nota ya está conservada");
        FijarCampoPrivado(cut, "_errorDetalle", true);
        FijarCampoPrivado(cut, "_detalle", null);

        await EscribirNotaAsync(cut, final);

        cut.WaitForAssertion(() => cut.FindComponents<ComposerNotaInterna>().Should().BeEmpty("control: el pintado siguiente retira el hilo"));
        await RecargarElHiloAsync(cut);
        cut.WaitForAssertion(() => cut.FindComponent<ComposerNotaInterna>().Instance.TextoSinGuardar.Should().Be(final));
    }

    /// <summary>Al reabrir la misma Conversación el panel lateral aparece antes que el hilo, y su nota fija ya se puede editar.</summary>
    [Fact]
    public async Task Una_nota_fija_editada_antes_de_que_el_hilo_se_vea_no_se_pierde_en_silencio()
    {
        var conversacion = Conversacion(AsuntoPerdido, ClienteRefrielectric);
        var escenario = new Escenario { Detalle = _ => DetalleDe(conversacion), NotaContacto = NotaDeCarmen() };
        escenario.Conversaciones.Add(conversacion);
        var (cut, _) = Renderizar(escenario);
        await SeleccionarFila(cut, AsuntoPerdido);
        cut.WaitForAssertion(() => cut.FindAll(".nota-fija").Should().ContainSingle());
        await InvocarPrivado(cut, "VolverABandejaAsync");
        var selectores = Retenida();
        escenario.Interceptar = p => p is ObtenerTiposDocumentoQuery ? selectores.Task : null;
        _ = InvocarPrivado(cut, "SeleccionarConversacionAsync", conversacion.Id);
        cut.WaitForAssertion(() => CampoPrivado<object?>(cut, "_detalle").Should().NotBeNull());
        cut.Render();
        cut.FindAll(".bandeja-cargando-texto").Should().ContainSingle("control: el hilo aún no se ve");
        await Boton(cut, ".nota-fija button", "Editar").ClickAsync(new MouseEventArgs());
        await cut.Find(".nota-fija-area").InputAsync(new ChangeEventArgs { Value = "Llamar por la tarde." });

        escenario.Interceptar = p => p is ObtenerConversacionPorIdQuery ? Ya(null) : null;
        await RecargarElHiloAsync(cut);

        cut.WaitForAssertion(() => cut.FindAll(".hilo-sin-acceso").Should().ContainSingle());
        TextoDelAviso(cut).Should().Contain("no se ha conservado");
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

    /// <summary>Lo que se cambia en un panel con la recarga ya empezada o ya fallida cuenta aunque un pintado lo haya retirado.</summary>
    [Theory]
    [InlineData("recargando")]
    [InlineData("fallida")]
    public async Task El_reparto_cambiado_durante_una_recarga_tambien_se_anuncia_perdido(string recarga)
    {
        var (cut, escenario, _, _) = await AbrirConTodosLosComponentesAsync();
        AvisaDePanelesAMedias(cut).Should().BeFalse("control: al empezar no había nada a medias");
        await cut.Find("input[aria-label='Fecha de emisión de seguro.pdf']").ChangeAsync(new ChangeEventArgs { Value = "2026-03-01" });
        if (recarga == "recargando")
        {
            FijarCampoPrivado(cut, "_cargandoDetalle", true);
        }
        else
        {
            FijarCampoPrivado(cut, "_errorDetalle", true);
            FijarCampoPrivado(cut, "_detalle", null);
        }
        cut.Render();
        cut.FindComponents<RepartoAdjuntosPanel>().Should().BeEmpty("control: el hilo se ha retirado");

        var antes = escenario.Interceptar;
        escenario.Interceptar = p => p is ObtenerConversacionPorIdQuery ? Ya(null) : antes(p);
        await RecargarElHiloAsync(cut);

        cut.WaitForAssertion(() => TextoDelAviso(cut).Should().Contain("cambios en el recordatorio y en el reparto de adjuntos"));
    }

    /// <summary>La recarga que falla conserva el hilo y lo vuelve a montar con un reparto vacío: el cambio se ha perdido igual.</summary>
    [Fact]
    public async Task El_reparto_que_una_recarga_fallida_vuelve_a_montar_vacio_se_anuncia_perdido()
    {
        var (cut, escenario, _, _) = await AbrirConTodosLosComponentesAsync();
        await cut.Find("input[aria-label='Fecha de emisión de seguro.pdf']").ChangeAsync(new ChangeEventArgs { Value = "2026-03-01" });
        var anterior = cut.FindComponent<RepartoAdjuntosPanel>().Instance;
        var antes = escenario.Interceptar;
        escenario.Interceptar = p => p is ObtenerConversacionPorIdQuery ? Task.FromException<object?>(new InvalidOperationException("boom")) : antes(p);
        await InvocarPrivado(cut, "CargarDetalleAsync");
        var nuevo = cut.FindComponent<RepartoAdjuntosPanel>().Instance;
        nuevo.Should().NotBeSameAs(anterior, "control: la recarga fallida ha vuelto a montar el hilo");
        nuevo.HayCambiosSinGuardar.Should().BeFalse("control: el nuevo está vacío");

        escenario.Interceptar = p => p is ObtenerConversacionPorIdQuery ? Ya(null) : antes(p);
        await RecargarElHiloAsync(cut);

        cut.WaitForAssertion(() => TextoDelAviso(cut).Should().Contain("cambios en el recordatorio y en el reparto de adjuntos"));
    }

    private static bool AvisaDePanelesAMedias(IRenderedComponent<Bandeja> cut) =>
        (bool)typeof(Bandeja).GetProperty("HayPanelesAMedias", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(cut.Instance)!;

    /// <summary>El recordatorio cambiado se aprueba, una recarga fallida retira el panel y el envío acaba bien: no se ha perdido nada.</summary>
    [Fact]
    public async Task Un_recordatorio_que_acaba_de_enviarse_con_su_panel_ya_retirado_no_se_anuncia_perdido()
    {
        var (cut, escenario, _, _) = await AbrirConTodosLosComponentesAsync();
        var antes = escenario.Interceptar;
        var envio = Retenida();
        escenario.Interceptar = p =>
            p is CaeManager.Application.Comunicaciones.Commands.AprobarRecordatorioConversacion.AprobarRecordatorioConversacionCommand ? envio.Task : antes(p);
        await cut.FindComponent<RecordatorioPropuesto>().FindAll("button").Single(b => b.TextContent.Trim() == "Revisar").ClickAsync(new MouseEventArgs());
        await cut.FindComponent<RecordatorioPropuesto>().Find("textarea").InputAsync(new ChangeEventArgs { Value = "Le recuerdo lo pendiente." });
        var aprobado = cut.FindComponent<RecordatorioPropuesto>().FindAll(".drawer-pie button")
            .Single(b => b.TextContent.Trim() == "Aprobar y enviar").ClickAsync(new MouseEventArgs());
        FijarCampoPrivado(cut, "_errorDetalle", true);
        FijarCampoPrivado(cut, "_detalle", null);
        cut.Render();
        cut.FindComponents<RecordatorioPropuesto>().Should().BeEmpty("control: el hilo se ha retirado");
        AvisaDePanelesAMedias(cut).Should().BeTrue("control: aún no se sabe si ha salido");

        escenario.Interceptar = p => p is ObtenerConversacionPorIdQuery ? Ya(null) : antes(p);
        await cut.InvokeAsync(() => envio.SetResult(Result.Exito()));
        await aprobado;

        cut.WaitForAssertion(() => cut.FindAll(".hilo-sin-acceso").Should().ContainSingle());
        TextoDelAviso(cut).Should().NotContain("cambios en el recordatorio");
    }

    /// <summary>La página conserva la referencia de la nota fija ya retirada: su texto no puede seguir preguntando al salir.</summary>
    [Fact]
    public async Task La_nota_fija_ya_retirada_no_pregunta_al_salir()
    {
        var (cut, _, _, _) = await AbrirConTodosLosComponentesAsync();
        await Boton(cut, ".nota-fija button", "Editar").ClickAsync(new MouseEventArgs());
        await cut.Find(".nota-fija-area").InputAsync(new ChangeEventArgs { Value = "Llamar por la tarde." });
        var notaFija = cut.FindComponent<NotaFijaContacto>().Instance;
        PreguntaPorRespuestaONota(cut).Should().BeTrue("control: montada y con texto");
        FijarCampoPrivado(cut, "_errorDetalle", true);
        FijarCampoPrivado(cut, "_detalle", null);

        cut.Render();

        cut.FindComponents<NotaFijaContacto>().Should().BeEmpty("control: se ha retirado");
        notaFija.TieneTextoSinGuardar.Should().BeTrue("control: conserva el texto de cuando se retiró");
        PreguntaPorRespuestaONota(cut).Should().BeFalse();
    }

    private static bool PreguntaPorRespuestaONota(IRenderedComponent<Bandeja> cut) =>
        (bool)typeof(Bandeja).GetProperty("HayRespuestaONotaAMedias", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(cut.Instance)!;

    /// <summary>
    /// Tras un cierre la página suelta sus referencias. Si la siguiente apertura se pinta sin un pintado intermedio, los componentes
    /// tienen que ser nuevos: reutilizados, Blazor no volvería a asignarlas y la página no sabría de sus cambios.
    /// </summary>
    [Fact]
    public async Task Otra_apertura_sin_pintado_intermedio_recupera_las_referencias_de_sus_componentes()
    {
        var (cut, _, _, _) = await AbrirConTodosLosComponentesAsync();
        var repartoAnterior = cut.FindComponent<RepartoAdjuntosPanel>().Instance;
        foreach (var referencia in new[] { "_reparto", "_composerNota", "_notaFija", "_panelSugerencia", "_medidorTiempo" })
            FijarCampoPrivado(cut, referencia, null);
        await cut.InvokeAsync(() => typeof(Bandeja).GetMethod("CambiarApertura", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(cut.Instance, null));
        cut.FindComponent<RepartoAdjuntosPanel>().Instance.Should().BeSameAs(repartoAnterior, "control: aún no se ha vuelto a pintar");

        cut.Render();

        CampoPrivado<object?>(cut, "_reparto").Should().BeSameAs(cut.FindComponent<RepartoAdjuntosPanel>().Instance).And.NotBeSameAs(repartoAnterior);
        CampoPrivado<object?>(cut, "_composerNota").Should().BeSameAs(cut.FindComponent<ComposerNotaInterna>().Instance);
        CampoPrivado<object?>(cut, "_panelSugerencia").Should().BeSameAs(cut.FindComponent<RespuestaSugeridaPanel>().Instance);
        CampoPrivado<object?>(cut, "_notaFija").Should().BeSameAs(cut.FindComponent<NotaFijaContacto>().Instance);
        CampoPrivado<object?>(cut, "_medidorTiempo").Should().BeSameAs(cut.FindComponent<MedidorTiempoGestion>().Instance);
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

    /// <summary>Tocado en el aviso ya no es lo que estaba saliendo, aunque acabe con el mismo texto.</summary>
    [Theory]
    [InlineData("respuesta")]
    [InlineData("nota")]
    public async Task Lo_que_se_edita_en_el_aviso_no_lo_retira_lo_que_estaba_en_vuelo(string que)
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
        await cut.Find($".hilo-sin-acceso-{que} textarea").InputAsync("Otra cosa");
        await cut.Find($".hilo-sin-acceso-{que} textarea").InputAsync("En camino");

        await cut.InvokeAsync(() => retenida.SetResult(que == "respuesta" ? Result.Exito() : Result.Exito(Guid.NewGuid())));
        await operacion;

        ValorEnElAviso(cut, que).Should().Be("En camino");
    }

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

    /// <summary>La consulta del buzón personal no mira si la conversación aún se alcanza: puede seguir trayendo su fila.</summary>
    [Fact]
    public async Task En_el_buzon_personal_la_conversacion_cerrada_no_vuelve_hasta_que_su_detalle_se_lee()
    {
        var (escenario, a, b, _) = TresConversaciones();
        foreach (var c in new[] { a, b })
            escenario.BuzonPersonal.Add(new MensajeBuzonPersonalDto(Guid.NewGuid(), c.Id, c.Asunto, "plataforma@example.invalid",
                "<p>Aviso.</p>", DateTime.UtcNow, true, null, default));
        var (cut, mediador) = Renderizar(escenario, "comunicaciones?vista=personal");
        var conAcceso = escenario.Interceptar;
        await AbrirPorIdAsync(cut, a);
        Filas().Should().Contain(a.Id, "control: se parte con su fila");
        await PerderElAccesoAsync(cut, escenario);
        var listas = mediador.Enviados.OfType<ObtenerMensajesBuzonPersonalQuery>().Count();

        await InvocarPrivado(cut, "CargarListaAsync");

        mediador.Enviados.OfType<ObtenerMensajesBuzonPersonalQuery>().Should().HaveCountGreaterThan(listas, "control: es una lista posterior al cierre");
        Filas().Should().Contain(b.Id).And.NotContain(a.Id);

        escenario.Interceptar = conAcceso;
        await AbrirPorIdAsync(cut, a);
        await InvocarPrivado(cut, "CargarListaAsync");
        Filas().Should().Contain(a.Id, "su detalle se ha vuelto a leer");

        List<Guid> Filas() => cut.FindComponents<FilaMensajeBuzonPersonal>().Select(f => f.Instance.Mensaje.ConversacionId).ToList();
    }

    /// <summary>La recarga que sigue a un envío confirmado descubre la pérdida de acceso: lo enviado no es algo descartado.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task El_aviso_no_cuenta_como_descartado_el_adjunto_que_ya_se_envio(bool conOtroAdjunto)
    {
        var (escenario, _, _) = HiloAbierto();
        var hilo = escenario.Interceptar;
        var envio = Retenida();
        escenario.Interceptar = p => p is ResponderConversacionCommand ? envio.Task : hilo(p);
        var (cut, _) = Renderizar(escenario);
        await SeleccionarFila(cut, AsuntoPerdido);
        await Escribir(cut, "En camino");
        await AdjuntarAsync(cut, ArchivoListo("tc2.pdf"));
        var operacion = Enviar(cut);
        if (conOtroAdjunto) await AdjuntarAsync(cut, ArchivoListo("dni.pdf"));
        escenario.Interceptar = p => p is ObtenerConversacionPorIdQuery ? Ya(null) : hilo(p);

        await cut.InvokeAsync(() => envio.SetResult(Result.Exito()));
        await operacion;

        cut.WaitForAssertion(() => cut.FindAll(".hilo-sin-acceso").Should().ContainSingle());
        TextoRescatado(cut, "respuesta").Should().BeNull();
        TextoDelAviso(cut).Contains("no se ha conservado", StringComparison.Ordinal).Should().Be(conOtroAdjunto);
    }

    // ---------------------------------------------------------------- el tramo que se guarda al retirar el medidor

    private static readonly Error TramoSinConversacion = Error.Crear("TiempoGestion.ConversacionNoEncontrada", "No encontramos esta conversación.");

    private void AdelantarElReloj() =>
        ((RelojAdelantable)Services.GetRequiredService<TimeProvider>()).Adelanto = TimeSpan.FromSeconds(30);

    [Fact]
    public async Task El_tramo_rechazado_al_retirar_el_medidor_en_una_recarga_fallida_cierra_la_conversacion()
    {
        var (cut, escenario, mediador, id) = await AbrirConTodosLosComponentesAsync("medidor");
        AdelantarElReloj();
        var lectura = Retenida();
        escenario.Interceptar = p => p switch
        {
            ObtenerConversacionPorIdQuery => lectura.Task,
            RegistrarTramoGestionCommand => Ya(Result.Fallo(TramoSinConversacion)),
            _ => RespuestaDeComponente(p, id, "medidor"),
        };

        var recarga = InvocarPrivado(cut, "CargarDetalleAsync");
        cut.WaitForAssertion(() => mediador.Enviados.OfType<RegistrarTramoGestionCommand>().Should().NotBeEmpty("control: el tramo se guarda al retirarlo"));
        await cut.InvokeAsync(() => lectura.SetException(new InvalidOperationException("boom")));
        await recarga;

        DebeEstarCerradaSinContenido(cut);
    }

    [Fact]
    public async Task El_tramo_rechazado_de_una_conversacion_que_ya_no_es_la_abierta_no_cierra_la_que_lo_es()
    {
        var (cut, escenario, mediador, id) = await AbrirConTodosLosComponentesAsync("medidor");
        var otra = Conversacion("Otra conversación", ClienteRefrielectric, "laura.gil@refrielectric.es");
        escenario.Conversaciones.Add(otra);
        escenario.Detalle = pedido => DetalleDe(escenario.Conversaciones.Single(c => c.Id == pedido));
        AdelantarElReloj();
        var tramo = Retenida();
        escenario.Interceptar = p => p is RegistrarTramoGestionCommand ? tramo.Task : RespuestaDeComponente(p, id, "medidor");
        await AbrirPorIdAsync(cut, otra);
        cut.WaitForAssertion(() => mediador.Enviados.OfType<RegistrarTramoGestionCommand>().Should().NotBeEmpty("control: el tramo de la anterior está en vuelo"));

        await cut.InvokeAsync(() => tramo.SetResult(Result.Fallo(TramoSinConversacion)));
        cut.Render();

        TituloAbierto(cut).Should().Be(otra.Asunto);
        cut.FindAll(".hilo-sin-acceso").Should().BeEmpty();
    }

    [Fact]
    public async Task El_tramo_rechazado_de_una_apertura_anterior_no_cierra_la_misma_conversacion_reabierta()
    {
        var (cut, escenario, mediador, id) = await AbrirConTodosLosComponentesAsync("medidor");
        var primera = escenario.Conversaciones.Single(c => c.Id == id);
        var otra = Conversacion("Otra conversación", ClienteRefrielectric, "laura.gil@refrielectric.es");
        escenario.Conversaciones.Add(otra);
        escenario.Detalle = pedido => DetalleDe(escenario.Conversaciones.Single(c => c.Id == pedido));
        AdelantarElReloj();
        var tramo = Retenida();
        escenario.Interceptar = p => p is RegistrarTramoGestionCommand ? tramo.Task : RespuestaDeComponente(p, id, "medidor");
        await AbrirPorIdAsync(cut, otra);
        cut.WaitForAssertion(() => mediador.Enviados.OfType<RegistrarTramoGestionCommand>().Should().NotBeEmpty("control: el tramo de la primera apertura está en vuelo"));
        await AbrirPorIdAsync(cut, primera);

        await cut.InvokeAsync(() => tramo.SetResult(Result.Fallo(TramoSinConversacion)));
        cut.Render();

        CampoPrivado<Guid?>(cut, "_conversacionSeleccionadaId").Should().Be(id);
        cut.FindAll(".hilo-sin-acceso").Should().BeEmpty();
    }

    // ---------------------------------------------------------------- la página ya no está

    /// <summary>Al salir de Comunicaciones la página se retira antes que el medidor, que guarda su último tramo después.</summary>
    [Fact]
    public async Task El_tramo_rechazado_al_salir_de_la_pagina_no_cambia_la_URL()
    {
        var (cut, escenario, mediador, id) = await AbrirConTodosLosComponentesAsync("medidor");
        var medidor = cut.FindComponent<MedidorTiempoGestion>().Instance;
        AdelantarElReloj();
        escenario.Interceptar = p => p is RegistrarTramoGestionCommand
            ? Ya(Result.Fallo(TramoSinConversacion)) : RespuestaDeComponente(p, id, "medidor");
        var navegacion = Services.GetRequiredService<NavigationManager>();
        var url = navegacion.Uri;
        url.Should().Contain(id.ToString(), "control: la conversación está en la URL");

        await cut.InvokeAsync(async () => await cut.Instance.DisposeAsync());
        await cut.InvokeAsync(async () => await medidor.DisposeAsync());

        mediador.Enviados.OfType<RegistrarTramoGestionCommand>().Should().NotBeEmpty("control: el tramo se guarda al salir");
        navegacion.Uri.Should().Be(url);
    }

    [Fact]
    public async Task Confirmar_el_abandono_al_elegir_otra_Empresa_gestionada_con_la_pagina_retirada_no_cambia_la_URL()
    {
        var conversacion = Conversacion(AsuntoPerdido, ClienteRefrielectric);
        var escenario = new Escenario { Detalle = _ => DetalleDe(conversacion) };
        escenario.Conversaciones.Add(conversacion);
        var (cut, _) = RenderizarConEmpresas(escenario, Responde(ConjuntoDeEmpresas(EmpresaActiva, EmpresaOtra)));
        cut.WaitForElement(".eg-boton");
        await SeleccionarFila(cut, AsuntoPerdido);
        await Escribir(cut, "A medias");
        var navegacion = Services.GetRequiredService<NavigationManager>();
        var url = navegacion.Uri;
        url.Should().Contain(conversacion.Id.ToString(), "control: la conversación está en la URL");
        await ElegirAsync(cut, "Construcciones Ebro");
        cut.WaitForAssertion(() => cut.FindAll(".modal-pie button").Should().Contain(x => x.TextContent.Trim() == "Salir y descartar"));

        await cut.InvokeAsync(async () => await cut.Instance.DisposeAsync());
        await cut.PulsarEnElAvisoAsync("Salir y descartar");

        navegacion.Uri.Should().Be(url);
        CampoPrivado<object?>(cut, "_eleccionEmpresa").Should().BeNull();
    }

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
