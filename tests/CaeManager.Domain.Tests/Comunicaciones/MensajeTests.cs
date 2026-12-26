using CaeManager.Domain.Comunicaciones;
using FluentAssertions;
using Xunit;

namespace CaeManager.Domain.Tests.Comunicaciones;

/// <summary>Auditoría módulo 6: CuerpoHtml no tenía ningún tope defensivo — un cuerpo entrante podía crecer sin cota.</summary>
public class MensajeTests
{
    private static Mensaje CrearMensaje(string cuerpoHtml) =>
        new(Guid.NewGuid(), DireccionMensaje.Entrante, CanalConversacion.Correo, "cliente@ejemplo.com", cuerpoHtml,
            new DateTime(2026, 8, 30, 10, 0, 0, DateTimeKind.Utc));

    [Fact]
    public void Un_cuerpo_normal_no_se_altera()
    {
        var mensaje = CrearMensaje("<p>Hola, adjunto el certificado.</p>");

        mensaje.CuerpoHtml.Should().Be("<p>Hola, adjunto el certificado.</p>");
    }

    [Fact]
    public void Un_cuerpo_que_supera_el_maximo_se_trunca_en_vez_de_perder_el_mensaje()
    {
        var cuerpoDemasiadoLargo = new string('a', Mensaje.LongitudMaximaCuerpoHtml + 1000);

        var mensaje = CrearMensaje(cuerpoDemasiadoLargo);

        mensaje.CuerpoHtml.Should().HaveLength(Mensaje.LongitudMaximaCuerpoHtml);
    }

    [Fact]
    public void Un_cuerpo_que_se_trunca_no_deja_medio_caracter()
    {
        var mensaje = CrearMensaje(new string('a', Mensaje.LongitudMaximaCuerpoHtml - 1) + "😀");

        mensaje.CuerpoHtml.Should().HaveLength(Mensaje.LongitudMaximaCuerpoHtml - 1);
        char.IsSurrogate(mensaje.CuerpoHtml[^1]).Should().BeFalse();
    }

    [Fact]
    public void Un_cuerpo_exactamente_en_el_limite_no_se_trunca()
    {
        var cuerpoEnElLimite = new string('a', Mensaje.LongitudMaximaCuerpoHtml);

        var mensaje = CrearMensaje(cuerpoEnElLimite);

        mensaje.CuerpoHtml.Should().HaveLength(Mensaje.LongitudMaximaCuerpoHtml);
    }

    /// <summary>Quien repite el guardado de un mensaje ya enviado fija el identificador para no dejar dos.</summary>
    [Fact]
    public void El_identificador_se_puede_fijar_y_no_puede_estar_vacio()
    {
        var conversacion = new Conversacion("Hilo", Guid.NewGuid());
        var id = Guid.NewGuid();
        Mensaje Agregar(Guid? mensajeId) => conversacion.AgregarMensaje(
            DireccionMensaje.Saliente, CanalConversacion.Correo, "cae@ejemplo.es", "Hola", mensajeId: mensajeId);

        Agregar(id).Id.Should().Be(id);
        Agregar(null).Id.Should().NotBe(Guid.Empty).And.NotBe(id);
        FluentActions.Invoking(() => Agregar(Guid.Empty)).Should().Throw<ArgumentException>();
    }
}
