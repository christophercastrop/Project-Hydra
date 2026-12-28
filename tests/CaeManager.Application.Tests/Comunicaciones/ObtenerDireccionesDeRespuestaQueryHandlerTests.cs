using CaeManager.Application.Common;
using CaeManager.Application.Comunicaciones.Queries.ObtenerDireccionesDeRespuesta;
using CaeManager.Application.Integraciones;
using CaeManager.Application.Tests.Clientes;
using CaeManager.Application.Tests.Common;
using CaeManager.Application.Tests.Integraciones;
using CaeManager.Domain.Comunicaciones;
using CaeManager.Domain.Integraciones;
using FluentAssertions;
using Xunit;

namespace CaeManager.Application.Tests.Comunicaciones;

/// <summary>Las direcciones entre las que elegir solo se leen del buzón para quien podría responder a la conversación.</summary>
public class ObtenerDireccionesDeRespuestaQueryHandlerTests
{
    private readonly ConexionIntegracion _conexion = new ConexionIntegracion("cae@cliente.com", "Buzón CAE").Verificada();
    private readonly Microsoft365GraphClientFalso _graph = new()
    {
        MensajeADevolver = new MensajeGraphDto(
            "graph-msg-1", "hilo-1", "Vigencias", "contraparte@ejemplo.com", "<p>hola</p>", DateTime.UtcNow, [], [],
            ResponderA: ["Contraparte@ejemplo.com", "buzon@otra.example", DireccionesDeRespuesta.SinLeer, "BUZON@otra.example"]),
    };

    private async Task<Domain.Common.Result<DireccionesDeRespuestaDto>> LeerAsync(Conversacion conversacion, IAlcanceDatosService? alcance = null)
    {
        var conversaciones = new ConversacionRepositorioFalso();
        conversaciones.Agregar(conversacion);
        var conexiones = new ConexionIntegracionRepositorioFalso();
        conexiones.Agregar(_conexion);
        var credenciales = new CredencialIntegracionRepositorioFalso();
        credenciales.Agregar(new CredencialIntegracion(_conexion.Id, "refresh-token"));
        return await new ObtenerDireccionesDeRespuestaQueryHandler(
                conversaciones, conexiones, alcance ?? new AlcanceDatosServiceFalso(), new AccesoGraphService(credenciales, _graph), _graph)
            .Handle(new ObtenerDireccionesDeRespuestaQuery(conversacion.Id), CancellationToken.None);
    }

    private Conversacion ConEntrante()
    {
        var conversacion = new Conversacion("Vigencias", clienteId: Guid.NewGuid());
        conversacion.AsociarConexion(_conexion.Id, "hilo-1");
        conversacion.AgregarMensaje(
            DireccionMensaje.Entrante, CanalConversacion.Correo, "contraparte@ejemplo.com", "<p>hola</p>", mensajeExternoId: "graph-msg-1");
        return conversacion;
    }

    [Fact]
    public async Task Devuelve_a_quien_escribio_y_las_otras_sin_repetir_ni_las_que_no_se_leen()
    {
        var conversacion = ConEntrante();

        var resultado = await LeerAsync(conversacion);

        resultado.Valor.Should().BeEquivalentTo(
            new DireccionesDeRespuestaDto(conversacion.Version, "contraparte@ejemplo.com", ["buzon@otra.example"]));
    }

    [Fact]
    public async Task Fuera_del_alcance_no_se_abre_el_buzon()
    {
        var resultado = await LeerAsync(ConEntrante(), new AlcanceDatosServiceFalso(tieneAccesoTotal: false, clienteIdsVisibles: [Guid.NewGuid()]));

        resultado.Error.Codigo.Should().Be("Conversacion.NoEncontrada");
        _graph.BuzonesUsados.Should().BeEmpty();
    }
}
