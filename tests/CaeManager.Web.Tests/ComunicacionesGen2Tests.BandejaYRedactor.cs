using Bunit;
using CaeManager.Application.Comunicaciones.Commands.AplicarMacro;
using CaeManager.Application.Comunicaciones.Commands.AsignarAdjuntosLote;
using CaeManager.Application.Comunicaciones.Commands.EnviarMensajeNuevo;
using CaeManager.Application.Comunicaciones.Commands.MigrarConversacionACorreo;
using CaeManager.Application.Comunicaciones.Queries.ObtenerConversacionPorId;
using CaeManager.Application.Comunicaciones.Queries.ObtenerConversaciones;
using CaeManager.Application.Comunicaciones.Queries.ObtenerMensajesBuzonPersonal;
using CaeManager.Application.Comunicaciones.Queries.ObtenerRepartoAdjuntos;
using CaeManager.Application.Empresas.Queries.ObtenerEmpresasParaSelector;
using CaeManager.Application.TiposDocumento.Queries.ObtenerTiposDocumento;
using CaeManager.Application.Trabajadores.Queries.ObtenerTrabajadoresParaSelector;
using CaeManager.Domain.Comunicaciones;
using CaeManager.Domain.Documentos;
using CaeManager.Web.Components.DesignSystem;
using CaeManager.Web.Features.Comunicaciones.Components;
using CaeManager.Web.Features.Comunicaciones.Pages;
using FluentAssertions;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace CaeManager.Web.Tests;

/// <summary>La bandeja conserva lo que la persona tiene delante y el redactor envía el texto tal como se escribió.</summary>
public partial class ComunicacionesGen2Tests
{
    private const string TextoEscrito = "Hola,\nfalta el TC2.\n\nA & B <urgente>";
    private const string HtmlDelTextoEscrito = "<p>Hola,<br>falta el TC2.</p><p>A &amp; B &lt;urgente&gt;</p>";

    private static Escenario EscenarioConFilas(int cuantas)
    {
        var escenario = new Escenario();
        for (var i = 1; i <= cuantas; i++)
            escenario.Conversaciones.Add(Conversacion($"Asunto {i:00}", escenario.Clientes[0]));
        escenario.Detalle = id => DetalleDe(escenario.Conversaciones.Single(c => c.Id == id));
        return escenario;
    }

    [Fact]
    public async Task La_relectura_de_fondo_no_ensena_el_esqueleto_ni_vacia_la_lista_ni_los_recuentos()
    {
        var escenario = EscenarioConFilas(3);
        var (cut, _) = Renderizar(escenario);
        cut.WaitForAssertion(() => cut.FindAll(".bandeja-canal-cifras").Should().NotBeEmpty());
        var cifras = cut.FindAll(".bandeja-canal-cifras").Select(c => c.TextContent).ToList();
        var lectura = new TaskCompletionSource<object?>(TaskCreationOptions.RunContinuationsAsynchronously);
        escenario.Interceptar = p => p is ObtenerConversacionesQuery ? lectura.Task : null;

        var aviso = RecibirMensajeAsync(cut, Guid.NewGuid());

        cut.FindAll(".carga-lista").Should().BeEmpty();
        AsuntosVisibles(cut).Should().HaveCount(3);
        cut.FindAll(".bandeja-canal-cifras").Select(c => c.TextContent).Should().Equal(cifras);

        escenario.Interceptar = _ => null;
        await cut.InvokeAsync(() => lectura.SetResult(escenario.Pagina(new ObtenerConversacionesQuery())));
        await aviso;
    }

    [Fact]
    public async Task Si_la_relectura_de_fondo_falla_la_lista_se_conserva_y_se_dice()
    {
        var escenario = EscenarioConFilas(3);
        var (cut, _) = Renderizar(escenario);
        escenario.Interceptar = p => p is ObtenerConversacionesQuery
            ? Task.FromException<object?>(new InvalidOperationException("sin base de datos"))
            : null;

        await RecibirMensajeAsync(cut, Guid.NewGuid());

        AsuntosVisibles(cut).Should().HaveCount(3);
        cut.Markup.Should().Contain("No se ha podido actualizar la lista");

        escenario.Interceptar = _ => null;
        await cut.FindAll("button").Single(b => b.TextContent.Trim() == "Recargar la lista").ClickAsync(new MouseEventArgs());

        cut.Markup.Should().NotContain("No se ha podido actualizar la lista");
        AsuntosVisibles(cut).Should().HaveCount(3);
    }

    [Fact]
    public async Task Cambiar_de_filtro_sigue_ensenando_el_esqueleto()
    {
        var escenario = EscenarioConFilas(3);
        var (cut, _) = Renderizar(escenario);
        var lectura = new TaskCompletionSource<object?>(TaskCreationOptions.RunContinuationsAsynchronously);
        escenario.Interceptar = p => p is ObtenerConversacionesQuery ? lectura.Task : null;

        var cambio = SelectorDeCliente(cut).ChangeAsync(new() { Value = ClienteEbroId.ToString() });

        cut.WaitForAssertion(() => cut.FindAll(".carga-lista").Should().NotBeEmpty());
        escenario.Interceptar = _ => null;
        await cut.InvokeAsync(() => lectura.SetResult(escenario.Pagina(new ObtenerConversacionesQuery())));
        await cambio;
    }

    [Fact]
    public async Task Una_pagina_que_se_queda_sin_filas_carga_la_ultima_pagina_que_existe()
    {
        var escenario = EscenarioConFilas(25);
        var (cut, mediador) = Renderizar(escenario);
        await cut.FindAll("button").First(b => b.TextContent.Trim() == "Siguiente").ClickAsync(new MouseEventArgs());
        cut.WaitForAssertion(() => AsuntosVisibles(cut).Should().HaveCount(5));
        escenario.Conversaciones.RemoveRange(18, 7);
        var antes = mediador.Enviados.OfType<ObtenerConversacionesQuery>().Count(q => q.TamanoPagina == 20);

        await RecibirMensajeAsync(cut, Guid.NewGuid());

        cut.WaitForAssertion(() => AsuntosVisibles(cut).Should().HaveCount(18));
        mediador.Enviados.OfType<ObtenerConversacionesQuery>().Where(q => q.TamanoPagina == 20).Skip(antes)
            .Select(q => q.Pagina).Should().Equal(2, 1);
    }

    [Fact]
    public async Task Si_la_ultima_pagina_no_se_puede_leer_la_pagina_mirada_no_cambia()
    {
        var escenario = EscenarioConFilas(25);
        var (cut, mediador) = Renderizar(escenario);
        await cut.FindAll("button").First(b => b.TextContent.Trim() == "Siguiente").ClickAsync(new MouseEventArgs());
        cut.WaitForAssertion(() => AsuntosVisibles(cut).Should().HaveCount(5));
        escenario.Conversaciones.RemoveRange(18, 7);
        var antes = mediador.Enviados.OfType<ObtenerConversacionesQuery>().Count(q => q.TamanoPagina == 20);
        escenario.Interceptar = p => p is ObtenerConversacionesQuery { TamanoPagina: 20, Pagina: 1 }
            ? Task.FromException<object?>(new InvalidOperationException("sin base de datos"))
            : null;

        await RecibirMensajeAsync(cut, Guid.NewGuid());
        cut.WaitForAssertion(() => cut.Markup.Should().Contain("No se ha podido actualizar la lista"));
        escenario.Interceptar = _ => null;
        await cut.FindAll("button").Single(b => b.TextContent.Trim() == "Recargar la lista").ClickAsync(new MouseEventArgs());

        cut.WaitForAssertion(() => AsuntosVisibles(cut).Should().HaveCount(18));
        mediador.Enviados.OfType<ObtenerConversacionesQuery>().Where(q => q.TamanoPagina == 20).Skip(antes)
            .Select(q => q.Pagina).Should().Equal(2, 1, 2, 1);
    }

    [Fact]
    public async Task Siguiente_conversacion_no_abre_la_primera_fila_si_la_pagina_siguiente_ya_no_existe()
    {
        var escenario = EscenarioConFilas(21);
        var (cut, _) = Renderizar(escenario);
        await SeleccionarFila(cut, "Asunto 20");
        escenario.Conversaciones.RemoveAt(20);

        await Boton(cut, "button", "Siguiente conversación").ClickAsync(new MouseEventArgs());

        cut.WaitForAssertion(() => AsuntosVisibles(cut).Should().HaveCount(20));
        TituloAbierto(cut).Should().Be("Asunto 20");
        Boton(cut, "button", "Siguiente conversación").HasAttribute("disabled").Should().BeTrue("ya no hay ninguna detrás");
    }

    [Fact]
    public async Task La_relectura_de_fondo_del_buzon_personal_conserva_la_lista_y_dice_si_falla()
    {
        var escenario = new Escenario();
        escenario.BuzonPersonal.Add(new MensajeBuzonPersonalDto(Guid.NewGuid(), Guid.NewGuid(), "Aviso del buzón personal",
            "plataforma@example.invalid", "<p>Aviso.</p>", DateTime.UtcNow, true, null, default));
        var (cut, _) = Renderizar(escenario, "comunicaciones?vista=personal");
        cut.WaitForAssertion(() => cut.FindComponents<FilaMensajeBuzonPersonal>().Should().ContainSingle());
        var lectura = new TaskCompletionSource<object?>(TaskCreationOptions.RunContinuationsAsynchronously);
        escenario.Interceptar = p => p is ObtenerMensajesBuzonPersonalQuery ? lectura.Task : null;

        var aviso = RecibirMensajeAsync(cut, Guid.NewGuid());

        cut.FindComponents<FilaMensajeBuzonPersonal>().Should().ContainSingle("la relectura está en vuelo y la lista sigue a la vista");
        await cut.InvokeAsync(() => lectura.SetException(new InvalidOperationException("sin base de datos")));
        await aviso;
        cut.FindComponents<FilaMensajeBuzonPersonal>().Should().ContainSingle();
        cut.Markup.Should().Contain("No se ha podido actualizar la lista");

        escenario.Interceptar = _ => null;
        await cut.FindAll("button").Single(b => b.TextContent.Trim() == "Recargar la lista").ClickAsync(new MouseEventArgs());
        cut.Markup.Should().NotContain("No se ha podido actualizar la lista");
    }

    [Fact]
    public void Un_estado_que_no_existe_en_la_URL_no_tumba_la_pagina()
    {
        var escenario = EscenarioConFilas(3);

        var (cut, _) = Renderizar(escenario, "comunicaciones?estado=no-existe");

        cut.WaitForAssertion(() => AsuntosVisibles(cut).Should().HaveCount(3));
    }

    private static MensajeDetalleDto MensajeDe(DireccionMensaje direccion, int minutos, bool automatico) =>
        new(Guid.NewGuid(), direccion, CanalConversacion.Correo, "carmen.ruiz@refrielectric.es", "<p>Texto</p>",
            DateTime.UtcNow.AddMinutes(minutos), [], null, [], EsAutomatico: automatico);

    [Theory]
    [InlineData(DireccionMensaje.Saliente)]
    [InlineData(DireccionMensaje.Entrante)]
    public async Task Un_mensaje_automatico_posterior_no_cuenta_para_la_respuesta_sugerida(DireccionMensaje direccionDelAutomatico)
    {
        var escenario = EscenarioConFilas(1);
        var entrante = MensajeDe(DireccionMensaje.Entrante, -10, automatico: false);
        var automatico = MensajeDe(direccionDelAutomatico, -5, automatico: true);
        escenario.Detalle = id => DetalleDe(escenario.Conversaciones.Single(c => c.Id == id)) with { Mensajes = [entrante, automatico] };
        var (cut, _) = Renderizar(escenario);

        await SeleccionarFila(cut, "Asunto 01");

        cut.WaitForAssertion(() =>
        {
            var panel = cut.FindComponent<RespuestaSugeridaPanel>().Instance;
            panel.PuedeSugerir.Should().BeTrue();
            panel.UltimoEntranteId.Should().Be(entrante.Id);
        });
    }

    private async Task<(IRenderedComponent<Bandeja> Cut, MediadorControlado Mediador)> AbrirPorWhatsAppAsync(Escenario escenario)
    {
        escenario.Detalle = id => DetalleDe(escenario.Conversaciones.Single(c => c.Id == id)) with { Canal = CanalConversacion.WhatsApp };
        var render = Renderizar(escenario);
        await SeleccionarFila(render.Cut, "Asunto 01");
        return render;
    }

    [Fact]
    public async Task Pasar_de_WhatsApp_a_correo_envia_el_texto_escrito_como_HTML()
    {
        var escenario = EscenarioConFilas(1);
        var (cut, mediador) = await AbrirPorWhatsAppAsync(escenario);
        escenario.Interceptar = p => p is MigrarConversacionACorreoCommand
            ? Task.FromResult<object?>(CaeManager.Domain.Common.Result.Exito())
            : null;
        var composer = cut.FindComponent<ComposerBar>();
        await cut.InvokeAsync(() => composer.Instance.TextoChanged.InvokeAsync(TextoEscrito));
        await cut.InvokeAsync(() => composer.Instance.EmailFallbackChanged.InvokeAsync("contacto@example.invalid"));

        await cut.InvokeAsync(() => composer.Instance.OnEnviarFallbackCorreo.InvokeAsync());

        mediador.Enviados.OfType<MigrarConversacionACorreoCommand>().Should().ContainSingle()
            .Which.CuerpoHtml.Should().Be(HtmlDelTextoEscrito);
    }

    [Fact]
    public async Task Una_plantilla_insertada_en_WhatsApp_pasa_a_correo_sin_etiquetas_a_la_vista()
    {
        var escenario = EscenarioConFilas(1);
        var (cut, mediador) = await AbrirPorWhatsAppAsync(escenario);
        escenario.Interceptar = p => p switch
        {
            AplicarMacroCommand => Task.FromResult<object?>(CaeManager.Domain.Common.Result.Exito(
                "<p>Falta <strong>el DNI</strong>:</p><ul><li>DNI</li></ul>")),
            MigrarConversacionACorreoCommand => Task.FromResult<object?>(CaeManager.Domain.Common.Result.Exito()),
            _ => null
        };

        await cut.InvokeAsync(() => cut.FindComponent<ComposerBar>().Instance.OnAplicarMacro.InvokeAsync(Guid.NewGuid().ToString()));
        cut.WaitForAssertion(() => cut.FindComponent<ComposerBar>().Instance.Texto.Should().Contain("- DNI").And.NotContain("<"));
        var composer = cut.FindComponent<ComposerBar>();
        await cut.InvokeAsync(() => composer.Instance.EmailFallbackChanged.InvokeAsync("contacto@example.invalid"));
        await cut.InvokeAsync(() => composer.Instance.OnEnviarFallbackCorreo.InvokeAsync());

        mediador.Enviados.OfType<MigrarConversacionACorreoCommand>().Should().ContainSingle()
            .Which.CuerpoHtml.Should().Be("<p>Falta el DNI:</p><p>- DNI</p>");
    }

    [Fact]
    public async Task El_mensaje_nuevo_de_la_bandeja_envia_el_texto_escrito_como_HTML()
    {
        var escenario = EscenarioConFilas(1);
        var (cut, mediador) = Renderizar(escenario);
        escenario.Interceptar = p => p is EnviarMensajeNuevoCommand
            ? Task.FromResult<object?>(CaeManager.Domain.Common.Result.Exito(Guid.NewGuid()))
            : null;
        await Boton(cut, "button", "Redactar correo").ClickAsync(new MouseEventArgs());
        var destinatario = cut.FindAll(".drawer-panel input.campo-input")[0];
        await destinatario.InputAsync("contacto@example.invalid");
        await destinatario.BlurAsync();
        await cut.Find(".drawer-panel textarea").InputAsync(TextoEscrito);

        await cut.FindAll(".drawer-pie button").Single(b => b.TextContent.Trim() == "Enviar").ClickAsync(new MouseEventArgs());

        mediador.Enviados.OfType<EnviarMensajeNuevoCommand>().Should().ContainSingle()
            .Which.CuerpoHtml.Should().Be(HtmlDelTextoEscrito);
    }

    /// <summary>La bandeja entera, no el panel suelto: lo que se comprueba es que el aviso del reparto no lo desmonte.</summary>
    private async Task<IRenderedComponent<Bandeja>> RepartirDosAdjuntosAsync(EstadoAsignacionAdjunto primero, EstadoAsignacionAdjunto segundo)
    {
        Services.AddSingleton<ILogger<RepartoAdjuntosPanel>>(_ => NullLogger<RepartoAdjuntosPanel>.Instance);
        Services.AddSingleton<ILogger<PanelRevisionAdjunto>>(_ => NullLogger<PanelRevisionAdjunto>.Instance);
        var escenario = EscenarioConFilas(1);
        var trabajador = Guid.NewGuid();
        var tipo = Guid.NewGuid();
        AdjuntoRepartoDto Adjunto(string nombre) => new(Guid.NewGuid(), Guid.NewGuid(), nombre, "application/pdf", 1234,
            EstadoRepartoAdjunto.Pendiente, trabajador, null, tipo, null, null, null, null, null);
        var reparto = new List<AdjuntoRepartoDto> { Adjunto("a.pdf"), Adjunto("b.pdf") };
        escenario.Interceptar = p => p switch
        {
            ObtenerRepartoAdjuntosQuery => Task.FromResult<object?>(reparto.ToList()),
            ObtenerTrabajadoresParaSelectorQuery => Task.FromResult<object?>(
                new List<TrabajadorSelectorDto> { new(trabajador, "Marta Ruiz", null, null) }),
            ObtenerEmpresasParaSelectorQuery => Task.FromResult<object?>(new List<EmpresaSelectorDto>()),
            ObtenerTiposDocumentoQuery => Task.FromResult<object?>(new List<TipoDocumentoListaDto>
            {
                new(tipo, "DNI", null, false, 1, AmbitoAplicacion.Trabajador, default, default,
                    null, null, null, null, false, false, false, default, [])
            }),
            AsignarAdjuntosLoteCommand c => Task.FromResult<object?>(CaeManager.Domain.Common.Result.Exito<IReadOnlyList<ResultadoAsignacionAdjunto>>(
                c.Adjuntos.Select(a =>
                {
                    var i = reparto.FindIndex(x => x.Id == a.AdjuntoId);
                    var estado = i == 0 ? primero : segundo;
                    if (estado == EstadoAsignacionAdjunto.Asignado) reparto[i] = reparto[i] with { Estado = EstadoRepartoAdjunto.Asignado };
                    return new ResultadoAsignacionAdjunto(a.AdjuntoId, estado, null,
                        estado == EstadoAsignacionAdjunto.Asignado ? null : $"Motivo de {reparto[i].NombreArchivo}");
                }).ToList())),
            _ => null
        };
        var (cut, _) = Renderizar(escenario);
        await SeleccionarFila(cut, "Asunto 01");
        cut.WaitForAssertion(() => cut.Find("input[aria-label='Fecha de emisión de b.pdf']").Should().NotBeNull());
        await cut.Find("input[aria-label='Fecha de emisión de a.pdf']").ChangeAsync(new() { Value = "2026-01-10" });
        await cut.Find("input[aria-label='Fecha de emisión de b.pdf']").ChangeAsync(new() { Value = "2026-02-20" });

        await cut.FindAll(".adjb button").First(b => b.TextContent.Trim().StartsWith("Asignar ", StringComparison.Ordinal))
            .ClickAsync(new MouseEventArgs());
        return cut;
    }

    [Fact]
    public async Task Tras_repartir_un_lote_mixto_la_fila_sin_asignar_conserva_su_motivo_y_su_fecha()
    {
        var cut = await RepartirDosAdjuntosAsync(EstadoAsignacionAdjunto.Asignado, EstadoAsignacionAdjunto.NoAsignado);

        cut.WaitForAssertion(() =>
        {
            cut.Find(".adjb").TextContent.Should().Contain("Motivo de b.pdf");
            cut.Find("input[aria-label='Fecha de emisión de b.pdf']").GetAttribute("value").Should().Be("2026-02-20");
        });
    }

    [Fact]
    public async Task Si_no_se_asigna_ningun_adjunto_se_dice()
    {
        var cut = await RepartirDosAdjuntosAsync(EstadoAsignacionAdjunto.NoAsignado, EstadoAsignacionAdjunto.NoAsignado);

        cut.WaitForAssertion(() => Avisos().Should().Contain("No se ha asignado ningún documento. Revisa el motivo de cada adjunto."));
        cut.Find(".adjb").TextContent.Should().Contain("Motivo de a.pdf").And.Contain("Motivo de b.pdf");
    }
}
