using CaeManager.Application.Comunicaciones;
using CaeManager.Domain.Common;
using CaeManager.Domain.Comunicaciones;
using FluentAssertions;
using Xunit;

namespace CaeManager.Application.Tests.Comunicaciones;

public class RespuestasSinVerTests
{
    private readonly ConversacionRepositorioFalso _conversaciones = new();

    private Conversacion ConMensajes(params DireccionMensaje[] direcciones)
    {
        var conversacion = new Conversacion("Acceso", Guid.NewGuid());
        foreach (var direccion in direcciones) Agregar(conversacion, direccion);
        _conversaciones.Agregar(conversacion);
        return conversacion;
    }

    private static void Agregar(Conversacion conversacion, DireccionMensaje direccion, bool esAutomatico = false) =>
        conversacion.AgregarMensaje(direccion, CanalConversacion.Correo, "persona@ejemplo.test", "<p>Texto</p>", esAutomatico: esAutomatico);

    private static Guid[] Vistos(Conversacion conversacion) => [.. conversacion.Mensajes.Select(m => m.Id)];

    private Task<Result> ComprobarAsync(Conversacion conversacion, IReadOnlyCollection<Guid>? vistos) =>
        RespuestasSinVer.ComprobarAsync(_conversaciones, conversacion.Id, vistos, CancellationToken.None);

    [Fact]
    public async Task Si_ya_salio_otra_respuesta_no_se_envia_hasta_verla()
    {
        var conversacion = ConMensajes(DireccionMensaje.Entrante);
        var vistos = Vistos(conversacion);
        Agregar(conversacion, DireccionMensaje.Saliente);

        var resultado = await ComprobarAsync(conversacion, vistos);

        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Codigo.Should().Be(RespuestasSinVer.Codigo);
        (await ComprobarAsync(conversacion, Vistos(conversacion))).EsExitoso.Should().BeTrue("ya la ha leído");
    }

    [Fact]
    public async Task Un_mensaje_recibido_mientras_se_escribe_no_impide_responder()
    {
        var conversacion = ConMensajes(DireccionMensaje.Entrante);
        var vistos = Vistos(conversacion);
        Agregar(conversacion, DireccionMensaje.Entrante);

        (await ComprobarAsync(conversacion, vistos)).EsExitoso.Should().BeTrue();
    }

    [Fact]
    public async Task Un_acuse_automatico_no_es_la_respuesta_de_otra_persona()
    {
        var conversacion = ConMensajes(DireccionMensaje.Entrante);
        var vistos = Vistos(conversacion);
        Agregar(conversacion, DireccionMensaje.Saliente, esAutomatico: true);

        (await ComprobarAsync(conversacion, vistos)).EsExitoso.Should().BeTrue();
    }

    [Fact]
    public async Task Quien_no_responde_desde_el_hilo_abierto_no_se_comprueba() =>
        (await ComprobarAsync(ConMensajes(DireccionMensaje.Saliente), null)).EsExitoso.Should().BeTrue();

    [Fact]
    public async Task Un_hilo_sin_cambios_o_nuevo_y_vacio_permite_enviar()
    {
        var normal = ConMensajes(DireccionMensaje.Entrante, DireccionMensaje.Saliente, DireccionMensaje.Entrante);

        (await ComprobarAsync(normal, Vistos(normal))).EsExitoso.Should().BeTrue();
        (await ComprobarAsync(ConMensajes(), [])).EsExitoso.Should().BeTrue();
    }

    [Fact]
    public async Task Un_hilo_que_se_quedo_sin_los_mensajes_mostrados_no_permite_enviar_hasta_releerlo()
    {
        var origen = ConMensajes(DireccionMensaje.Entrante, DireccionMensaje.Saliente);
        var destino = ConMensajes(DireccionMensaje.Entrante);
        var vistos = Vistos(origen);
        destino.AbsorberMensajesDe(origen);

        var resultado = await ComprobarAsync(origen, vistos);

        resultado.EsFallido.Should().BeTrue("la respuesta puede estar en el hilo de destino");
        resultado.Error.Codigo.Should().Be(RespuestasSinVer.Codigo);
        (await ComprobarAsync(origen, Vistos(origen))).EsExitoso.Should().BeTrue("releído, decide quien responde: un hilo Cerrado no se prohíbe aquí");
    }

    /// <summary>Con un recuento, el mensaje que entra después de vincular taparía los que se fueron.</summary>
    [Fact]
    public async Task Un_mensaje_nuevo_tras_vincular_no_tapa_los_que_se_fueron()
    {
        var origen = ConMensajes(DireccionMensaje.Entrante);
        var vistos = Vistos(origen);
        ConMensajes().AbsorberMensajesDe(origen);
        Agregar(origen, DireccionMensaje.Entrante);

        (await ComprobarAsync(origen, vistos)).EsFallido.Should().BeTrue();
    }

    [Fact]
    public async Task Manda_lo_guardado_y_no_el_agregado_que_el_contexto_ya_tenia_cargado()
    {
        var conversacion = ConMensajes(DireccionMensaje.Entrante);
        _conversaciones.MensajesEnLaBase[conversacion.Id] = [];

        (await ComprobarAsync(conversacion, Vistos(conversacion))).EsFallido.Should().BeTrue();
    }
}