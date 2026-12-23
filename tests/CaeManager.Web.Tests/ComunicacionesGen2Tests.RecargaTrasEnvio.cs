using Bunit;
using CaeManager.Application.Comunicaciones.Commands.EnviarMensajeNuevo;
using CaeManager.Application.Comunicaciones.Commands.MigrarConversacionACorreo;
using CaeManager.Application.Comunicaciones.Commands.ResponderConversacion;
using CaeManager.Application.Comunicaciones.Queries.ObtenerConversaciones;
using CaeManager.Domain.Common;
using CaeManager.Web.Components.DesignSystem;
using CaeManager.Web.Features.Comunicaciones.Components;
using CaeManager.Web.Features.Comunicaciones.Pages;
using FluentAssertions;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace CaeManager.Web.Tests;

/// <summary>
/// El envío ha ido bien y lo que falla es releer: la pantalla no puede decir que no se envió ni dejar el borrador listo para
/// mandarlo otra vez. Las relecturas de la Bandeja recogen sus propios errores; para que uno salga hasta el envío, el registro
/// de la lista lanza al anotarlo (<see cref="LoggerQueLanzaAlFallarLaLista"/>).
/// </summary>
public partial class ComunicacionesGen2Tests
{
    private const string AvisoCambiosSinCargar = "No se han podido cargar los últimos cambios.";

    private sealed class LoggerQueLanzaAlFallarLaLista : ILogger<Bandeja>
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (formatter(state, exception).StartsWith("Error al cargar la lista", StringComparison.Ordinal))
                throw new InvalidOperationException("La recarga falla después de enviar.");
        }
    }

    private (IRenderedComponent<Bandeja> Cut, MediadorControlado Mediador, Escenario Escenario) RenderizarConRecargaQuePuedeFallar()
    {
        var conversacion = Conversacion("Documentación pendiente", ClienteRefrielectric);
        var escenario = new Escenario { Detalle = _ => DetalleDe(conversacion) };
        escenario.Conversaciones.Add(conversacion);
        Services.AddSingleton<ILogger<Bandeja>>(new LoggerQueLanzaAlFallarLaLista());
        var (cut, mediador) = Renderizar(escenario);
        return (cut, mediador, escenario);
    }

    private static void HacerFallarLaRecargaDeLaLista(Escenario escenario, Func<object, Task<object?>?> envio) =>
        escenario.Interceptar = p => p is ObtenerConversacionesQuery
            ? Task.FromException<object?>(new InvalidOperationException("Sin conexión."))
            : envio(p);

    private IEnumerable<string> Avisos() => Services.GetRequiredService<ToastService>().Mensajes.Select(t => t.Mensaje);

    [Fact]
    public async Task Una_respuesta_enviada_cuya_recarga_falla_no_se_anuncia_como_no_enviada()
    {
        var (cut, mediador, escenario) = RenderizarConRecargaQuePuedeFallar();
        await SeleccionarFila(cut, "Documentación pendiente");
        await Escribir(cut, "Recibido, gracias.");
        HacerFallarLaRecargaDeLaLista(escenario, _ => null);

        await Enviar(cut);

        Avisos().Should().BeEquivalentTo(["Respuesta enviada.", AvisoCambiosSinCargar]);
        cut.FindComponent<ComposerBar>().Instance.Texto.Should().BeEmpty("lo enviado no queda listo para mandarse otra vez");
        mediador.Enviados.OfType<ResponderConversacionCommand>().Should().ContainSingle();
    }

    [Fact]
    public async Task Un_correo_de_continuacion_enviado_cuya_recarga_falla_no_se_anuncia_como_no_enviado()
    {
        var (cut, mediador, escenario) = RenderizarConRecargaQuePuedeFallar();
        await SeleccionarFila(cut, "Documentación pendiente");
        var composer = cut.FindComponent<ComposerBar>();
        await cut.InvokeAsync(() => composer.Instance.TextoChanged.InvokeAsync("Recibido, gracias."));
        await cut.InvokeAsync(() => composer.Instance.EmailFallbackChanged.InvokeAsync("carmen.ruiz@refrielectric.es"));
        HacerFallarLaRecargaDeLaLista(escenario, p => p is MigrarConversacionACorreoCommand ? Task.FromResult<object?>(Result.Exito()) : null);

        await cut.InvokeAsync(() => composer.Instance.OnEnviarFallbackCorreo.InvokeAsync());

        Avisos().Should().BeEquivalentTo(
            ["Mensaje enviado por correo — la conversación continúa en este mismo hilo.", AvisoCambiosSinCargar]);
        cut.FindComponent<ComposerBar>().Instance.Texto.Should().BeEmpty();
        mediador.Enviados.OfType<MigrarConversacionACorreoCommand>().Should().ContainSingle();
    }

    [Fact]
    public async Task Un_mensaje_nuevo_enviado_cuya_recarga_falla_cierra_el_formulario_y_avisa_de_la_carga()
    {
        var (cut, mediador, escenario) = RenderizarConRecargaQuePuedeFallar();
        await Boton(cut, "button", "Redactar correo").ClickAsync(new MouseEventArgs());
        var destinatario = cut.FindAll(".drawer-panel input.campo-input")[0];
        await destinatario.InputAsync("contacto@example.invalid");
        await destinatario.BlurAsync();
        HacerFallarLaRecargaDeLaLista(escenario, p => p is EnviarMensajeNuevoCommand
            ? Task.FromResult<object?>(Result.Exito(Guid.NewGuid()))
            : null);

        await cut.FindAll(".drawer-pie button").Single(b => b.TextContent.Trim() == "Enviar").ClickAsync(new MouseEventArgs());

        Avisos().Should().BeEquivalentTo(["Mensaje enviado.", AvisoCambiosSinCargar]);
        cut.FindAll(".drawer-pie button").Should().NotContain(b => b.TextContent.Trim() == "Enviar");
        mediador.Enviados.OfType<EnviarMensajeNuevoCommand>().Should().ContainSingle();
    }
}
