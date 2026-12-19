using CaeManager.Application.Comunicaciones;
using CaeManager.Domain.Comunicaciones;
using FluentAssertions;
using Xunit;

namespace CaeManager.Application.Tests.Comunicaciones;

public class RespuestasSinVerTests
{
    private static Conversacion ConMensajes(params DireccionMensaje[] direcciones)
    {
        var conversacion = new Conversacion("Acceso", Guid.NewGuid());
        foreach (var direccion in direcciones)
            conversacion.AgregarMensaje(direccion, CanalConversacion.Correo, "persona@ejemplo.test", "<p>Texto</p>");
        return conversacion;
    }

    [Fact]
    public void Si_ya_salio_otra_respuesta_no_se_envia()
    {
        var conversacion = ConMensajes(DireccionMensaje.Entrante, DireccionMensaje.Saliente);

        var resultado = RespuestasSinVer.Comprobar(conversacion, salientesVistos: 0);

        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Codigo.Should().Be(RespuestasSinVer.Codigo);
        RespuestasSinVer.Comprobar(conversacion, salientesVistos: 1).EsExitoso.Should().BeTrue("ya la ha leído");
    }

    [Fact]
    public void Un_mensaje_recibido_mientras_se_escribe_no_impide_responder() =>
        RespuestasSinVer.Comprobar(ConMensajes(DireccionMensaje.Entrante, DireccionMensaje.Entrante), 0).EsExitoso.Should().BeTrue();

    [Fact]
    public void Un_acuse_automatico_no_es_la_respuesta_de_otra_persona()
    {
        var conversacion = ConMensajes(DireccionMensaje.Entrante);
        conversacion.AgregarMensaje(DireccionMensaje.Saliente, CanalConversacion.Correo, "buzon@ejemplo.test", "<p>Recibido.</p>", esAutomatico: true);

        RespuestasSinVer.Comprobar(conversacion, 0).EsExitoso.Should().BeTrue();
    }

    [Fact]
    public void Quien_no_responde_desde_el_hilo_abierto_no_se_comprueba() =>
        RespuestasSinVer.Comprobar(ConMensajes(DireccionMensaje.Saliente), null).EsExitoso.Should().BeTrue();
}