using System.Reflection;
using AngleSharp.Dom;
using Bunit;
using CaeManager.Application.Centros.Queries.ObtenerCentrosParaSelector;
using CaeManager.Application.Clientes.Queries.ObtenerClientePorId;
using CaeManager.Application.Clientes.Queries.ObtenerClientesParaSelector;
using CaeManager.Application.Common;
using CaeManager.Application.Comunicaciones;
using CaeManager.Application.Comunicaciones.Commands.ActualizarDocumentoDesdeAdjunto;
using CaeManager.Application.Comunicaciones.Commands.AsignarClienteConversacion;
using CaeManager.Application.Comunicaciones.Commands.CambiarPrioridadConversacion;
using CaeManager.Application.Comunicaciones.Commands.ConfirmarClasificacionRuidoMensaje;
using CaeManager.Application.Comunicaciones.Commands.DescartarSugerenciaGestion;
using CaeManager.Application.Comunicaciones.Commands.DescartarSugerenciaVisita;
using CaeManager.Application.Comunicaciones.Commands.VincularConversacion;
using CaeManager.Application.Gestiones.Commands.CrearGestionesParaTrabajador;
using CaeManager.Application.Telemetria.Commands.RegistrarTramoGestion;
using CaeManager.Application.Comunicaciones.Commands.AplicarMacro;
using CaeManager.Application.Comunicaciones.Commands.CambiarEstadoConversacion;
using CaeManager.Application.Comunicaciones.Commands.ResponderConversacion;
using CaeManager.Application.Comunicaciones.Commands.EnviarMensajeNuevo;
using CaeManager.Application.Comunicaciones.Queries.DetectarActualizacionDocumentoDesdeAdjunto;
using CaeManager.Application.Comunicaciones.Commands.PedirPrioridadValidacion;
using CaeManager.Application.Comunicaciones.Queries.ObtenerBorradorPedirPrioridad;
using CaeManager.Application.Comunicaciones.Queries.ObtenerCompanerosGestorCae;
using CaeManager.Application.Comunicaciones.Queries.ObtenerFormatosRequeridosCentro;
using CaeManager.Application.Empresas.Queries.ObtenerEmpresasParaSelector;
using CaeManager.Application.Integraciones.Queries.ObtenerConexionesIntegracion;
using CaeManager.Domain.Integraciones;
using CaeManager.Application.Comunicaciones.Eventos;
using CaeManager.Application.Comunicaciones.Queries.ObtenerConversacionPorId;
using CaeManager.Application.Comunicaciones.Queries.ObtenerConversaciones;
using CaeManager.Application.Comunicaciones.Queries.ObtenerMacros;
using CaeManager.Application.Comunicaciones.Queries.ObtenerMensajesBuzonPersonal;
using CaeManager.Application.Comunicaciones.Queries.ObtenerNotasInternasConversacion;
using CaeManager.Application.Comunicaciones.Queries.ObtenerRecordatorioPropuestoConversacion;
using CaeManager.Application.Comunicaciones.Queries.ObtenerRespuestaSugerida;
using CaeManager.Application.Comunicaciones.Commands.GenerarRespuestaSugerida;
using CaeManager.Application.Comunicaciones.Commands.ResolverRespuestaSugerida;
using CaeManager.Application.Contactos.Commands.FijarNotaContactoAgenda;
using CaeManager.Application.Contactos.Queries.ObtenerNotaContacto;
using CaeManager.Web.Features.Comunicaciones.Components;
using CaeManager.Application.Telemetria.Queries.ObtenerTiempoGestionConversacion;
using CaeManager.Application.TiposDocumento.Queries.ObtenerTiposDocumento;
using CaeManager.Application.Trabajadores.Queries.ObtenerTrabajadoresParaSelector;
using CaeManager.Domain.Comunicaciones;
using CaeManager.Application.Tenants;
using CaeManager.Domain.Common;
using CaeManager.Domain.Soporte;
using CaeManager.Domain.Tenants;
using CaeManager.Infrastructure.Autorizacion;
using CaeManager.Infrastructure.Comunicaciones;
using CaeManager.Infrastructure.Identity;
using CaeManager.Infrastructure.Persistence;
using CaeManager.Web.Components.DesignSystem;
using CaeManager.Web.Features.Comunicaciones.Pages;
using CaeManager.Web.Tests.Email;
using FluentAssertions;
using FluentValidation;
using FluentValidation.Results;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;

namespace CaeManager.Web.Tests;

/// <summary>
/// Un envío rechazado porque la conversación cambió vuelve a leer el hilo: el aviso pide revisarlo, y con el hilo antiguo
/// pintado un segundo clic enviaría sin que el Gestor CAE hubiera visto lo nuevo. Lo que tenía a medias se conserva.
/// </summary>
public partial class ComunicacionesGen2Tests
{
    private const string TextoDelMensajeNuevo = "Olvidad lo anterior, ya está resuelto.";

    private static Result FalloAlEnviar(string codigo) => Result.Fallo(Error.Crear(codigo, "La conversación ha cambiado."));

    private static ConversacionDetalleDto ConMensajeNuevo(ConversacionDetalleDto detalle) => detalle with
    {
        FechaUltimoMensajeUtc = detalle.FechaUltimoMensajeUtc.AddMinutes(1),
        Mensajes = [.. detalle.Mensajes, detalle.Mensajes[0] with
        {
            Id = Guid.NewGuid(), CuerpoHtml = $"<p>{TextoDelMensajeNuevo}</p>", FechaUtc = detalle.FechaUltimoMensajeUtc.AddMinutes(1)
        }]
    };

    [Theory]
    [InlineData("Conversacion.CambioAntesDeEnviar")]
    [InlineData("Conversacion.VinculadaAOtra")]
    [InlineData("Recordatorio.YaNoAplica")]
    public async Task Si_la_conversacion_cambio_antes_de_enviar_se_ve_lo_nuevo_y_no_se_pierde_nada_de_lo_escrito(string codigo)
    {
        var (escenario, cut, mediador) = await SugerenciaRevisadaEnElRedactorAsync();
        var composer = cut.FindComponent<ComposerBar>().Instance;
        await cut.InvokeAsync(() => composer.TextoChanged.InvokeAsync(TextoSugerido + " Un saludo."));
        await AdjuntarAsync(cut, ArchivoListo("tc2.pdf"));
        await cut.InvokeAsync(() => composer.EmailFallbackChanged.InvokeAsync("otra@refrielectric.es"));
        var detalle = escenario.Detalle(escenario.Conversaciones[0].Id)!;
        escenario.AlResponder = _ =>
        {
            escenario.Detalle = _ => ConMensajeNuevo(detalle);
            return FalloAlEnviar(codigo);
        };
        cut.Markup.Should().NotContain(TextoDelMensajeNuevo, "control del instrumento");

        await Enviar(cut);

        cut.WaitForAssertion(() => cut.Markup.Should().Contain(TextoDelMensajeNuevo, "hay que verlo antes de volver a enviar"));
        Services.GetRequiredService<ToastService>().Mensajes.Should().Contain(t => t.Mensaje == "La conversación ha cambiado.");
        var actual = cut.FindComponent<ComposerBar>().Instance;
        actual.Should().BeSameAs(composer, "la recarga es en sitio: no desmonta lo que se está escribiendo");
        actual.Texto.Should().Be(TextoSugerido + " Un saludo.");
        actual.AdjuntosPendientes.Should().ContainSingle(a => a.NombreArchivo == "tc2.pdf");
        actual.EmailFallback.Should().Be("otra@refrielectric.es");

        await Enviar(cut);

        var enviados = mediador.Enviados.OfType<ResponderConversacionCommand>().ToList();
        enviados.Should().HaveCount(2, "ya revisado, se puede volver a enviar");
        enviados[0].RespuestaSugeridaId.Should().NotBeNull("control: el texto sale de una sugerencia de Vega");
        enviados[1].RespuestaSugeridaId.Should().Be(enviados[0].RespuestaSugeridaId, "la recarga no le quita la marca");
    }

    /// <summary>El mismo caso por la dirección alternativa (WhatsApp fuera de ventana, <c>EnviarFallbackCorreoAsync</c>).</summary>
    [Fact]
    public async Task Si_la_conversacion_cambio_antes_de_enviar_por_la_direccion_alternativa_tambien_se_ve_lo_nuevo()
    {
        var (escenario, a, _, _) = TresConversaciones();
        var detalle = DetalleDe(a);
        escenario.Detalle = _ => detalle;
        escenario.Interceptar = p =>
        {
            if (p is not CaeManager.Application.Comunicaciones.Commands.MigrarConversacionACorreo.MigrarConversacionACorreoCommand) return null;
            detalle = ConMensajeNuevo(detalle);
            return Ya(FalloAlEnviar("Conversacion.CambioAntesDeEnviar"));
        };
        var (cut, _) = Renderizar(escenario);
        await SeleccionarFila(cut, a.Asunto);
        var composer = cut.FindComponent<ComposerBar>().Instance;
        await cut.InvokeAsync(() => composer.TextoChanged.InvokeAsync("Respuesta a medias."));
        await cut.InvokeAsync(() => composer.EmailFallbackChanged.InvokeAsync("carmen.ruiz@refrielectric.es"));

        await cut.InvokeAsync(() => composer.OnEnviarFallbackCorreo.InvokeAsync());

        cut.WaitForAssertion(() => cut.Markup.Should().Contain(TextoDelMensajeNuevo));
        var actual = cut.FindComponent<ComposerBar>().Instance;
        actual.Texto.Should().Be("Respuesta a medias.");
        actual.EmailFallback.Should().Be("carmen.ruiz@refrielectric.es");
    }

    /// <summary>Se compara por código: otro motivo con el mismo texto no recarga nada.</summary>
    [Fact]
    public async Task Un_envio_rechazado_por_otro_motivo_no_vuelve_a_leer_el_hilo()
    {
        var (escenario, a, _, _) = TresConversaciones();
        escenario.AlResponder = _ => FalloAlEnviar("Conversacion.ConexionNoDisponible");
        var (cut, mediador) = Renderizar(escenario);
        await SeleccionarFila(cut, a.Asunto);
        await Escribir(cut, "Respuesta a medias.");
        var antes = DetallesPedidos(mediador, a.Id);

        await Enviar(cut);

        DetallesPedidos(mediador, a.Id).Should().Be(antes);
        TextoDelRedactor(cut).Should().Be("Respuesta a medias.");
    }

    /// <summary>
    /// El rechazo llega con otra conversación abierta, o con la misma abierta otra vez: el hilo que hay delante no es el de ese
    /// envío y no se recarga ni pierde su borrador.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Un_envio_rechazado_con_otra_apertura_no_recarga_la_que_hay_abierta(bool vuelveALaMisma)
    {
        var (escenario, a, _, c) = TresConversaciones();
        var envio = Retenida();
        escenario.Interceptar = p => p is ResponderConversacionCommand ? envio.Task : null;
        var (cut, mediador) = Renderizar(escenario);
        await SeleccionarFila(cut, a.Asunto);
        await Escribir(cut, "Respuesta de A.");
        var enVuelo = Enviar(cut);
        mediador.Enviados.OfType<ResponderConversacionCommand>().Should().ContainSingle("control: el envío está en vuelo");
        await AbrirPorIdAsync(cut, c);
        if (vuelveALaMisma) await AbrirPorIdAsync(cut, a);
        await cut.InvokeAsync(() => cut.FindComponent<ComposerBar>().Instance.TextoChanged.InvokeAsync("Borrador de ahora."));
        var antes = (DetallesPedidos(mediador, a.Id), DetallesPedidos(mediador, c.Id));

        await CompletarYProcesarAsync(cut, envio, FalloAlEnviar("Conversacion.CambioAntesDeEnviar"));
        await enVuelo;
        cut.Render();

        (DetallesPedidos(mediador, a.Id), DetallesPedidos(mediador, c.Id)).Should().Be(antes);
        TextoDelRedactor(cut).Should().Be("Borrador de ahora.");
    }

    /// <summary>El recordatorio propuesto tiene el mismo problema: su drawer tapa el hilo y dejaba el antiguo pintado debajo.</summary>
    [Fact]
    public async Task Si_la_conversacion_cambio_antes_de_enviar_el_recordatorio_se_ve_lo_nuevo_y_no_se_pierde_lo_escrito()
    {
        var (escenario, a, _, _) = TresConversaciones();
        var detalle = DetalleDe(a);
        escenario.Detalle = _ => detalle;
        escenario.Interceptar = p =>
        {
            switch (p)
            {
                case ObtenerRecordatorioPropuestoConversacionQuery:
                    return Ya(new RecordatorioPropuestoDto(
                        a.Id, new DateTime(2026, 10, 16, 8, 0, 0, DateTimeKind.Utc), new DateTime(2026, 10, 20, 5, 0, 0, DateTimeKind.Utc),
                        "cae@mnorte.example"));
                case CaeManager.Application.Comunicaciones.Commands.AprobarRecordatorioConversacion.AprobarRecordatorioConversacionCommand:
                    detalle = ConMensajeNuevo(detalle);
                    return Ya(FalloAlEnviar("Conversacion.CambioAntesDeEnviar"));
                default:
                    return null;
            }
        };
        var (cut, _) = Renderizar(escenario);
        await SeleccionarFila(cut, a.Asunto);
        cut.WaitForAssertion(() => cut.FindAll(".recordatorio-propuesto").Should().ContainSingle());
        await cut.Find(".composer-nota-interna textarea").InputAsync(new ChangeEventArgs { Value = "Nota a medias." });
        var recordatorio = cut.FindComponent<RecordatorioPropuesto>();
        await recordatorio.FindAll("button").Single(b => b.TextContent.Trim() == "Revisar").ClickAsync(new MouseEventArgs());

        await recordatorio.FindAll(".drawer-pie button").Single(b => b.TextContent.Trim() == "Aprobar y enviar").ClickAsync(new MouseEventArgs());

        cut.WaitForAssertion(() => cut.Markup.Should().Contain(TextoDelMensajeNuevo));
        cut.FindAll(".drawer-pie").Should().BeEmpty("el drawer tapa el hilo que hay que revisar");
        cut.FindAll(".recordatorio-propuesto").Should().ContainSingle("la propuesta sigue: se puede volver a aprobar");
        cut.FindComponent<ComposerNotaInterna>().Instance.TieneTextoSinGuardar.Should().BeTrue("la recarga es en sitio");
    }
}
