using CaeManager.Application.Common;
using CaeManager.Application.Comunicaciones;
using CaeManager.Application.Comunicaciones.Commands.ResponderConversacion;
using CaeManager.Application.Integraciones;
using CaeManager.Application.Tests.Clientes;
using CaeManager.Application.Tests.Common;
using CaeManager.Application.Tests.Integraciones;
using CaeManager.Domain.Common;
using CaeManager.Domain.Comunicaciones;
using CaeManager.Domain.Integraciones;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace CaeManager.Application.Tests.Comunicaciones;

/// <summary>
/// El «Para» de una respuesta es el último entrante con desempate determinista (FechaUtc DESC, Id DESC con el orden de
/// uuid de PostgreSQL), el mismo que resuelve la vista de propuestas en la base de datos.
/// </summary>
public class ResponderConversacionUltimoEntranteTests
{
    private static readonly DateTime Fecha = new(2026, 11, 30, 10, 0, 0, DateTimeKind.Utc);

    private static Mensaje Entrante(Conversacion conversacion, Guid id, string remitente, DateTime fecha)
    {
        var mensaje = conversacion.AgregarMensaje(
            DireccionMensaje.Entrante, CanalConversacion.Correo, remitente, "<p>hola</p>", fecha, mensajeExternoId: $"ext-{remitente}");
        typeof(Entity).GetProperty(nameof(Entity.Id))!.SetValue(mensaje, id);
        return mensaje;
    }

    [Fact]
    public void Con_igual_FechaUtc_gana_el_Id_mayor_en_orden_de_PostgreSQL_sea_cual_sea_el_orden_de_insercion()
    {
        var menor = Guid.Parse("00000000-0000-0000-0000-000000000001");
        var mayor = Guid.Parse("00000000-0000-0000-0000-000000000002");

        foreach (var mayorPrimero in new[] { true, false })
        {
            var conversacion = new Conversacion("Hilo");
            if (mayorPrimero)
            {
                Entrante(conversacion, mayor, "mayor@x.com", Fecha);
                Entrante(conversacion, menor, "menor@x.com", Fecha);
            }
            else
            {
                Entrante(conversacion, menor, "menor@x.com", Fecha);
                Entrante(conversacion, mayor, "mayor@x.com", Fecha);
            }

            UltimoMensajeEntrante.Elegir(conversacion.Mensajes)!.Remitente.Should().Be("mayor@x.com");
        }
    }

    [Fact]
    public void Una_FechaUtc_posterior_gana_aunque_su_Id_sea_menor()
    {
        var conversacion = new Conversacion("Hilo");
        Entrante(conversacion, Guid.Parse("ffffffff-0000-0000-0000-000000000000"), "viejo@x.com", Fecha);
        Entrante(conversacion, Guid.Parse("00000000-0000-0000-0000-000000000001"), "nuevo@x.com", Fecha.AddSeconds(1));

        UltimoMensajeEntrante.Elegir(conversacion.Mensajes)!.Remitente.Should().Be("nuevo@x.com");
    }

    [Fact]
    public void Sin_mensajes_devuelve_null()
    {
        UltimoMensajeEntrante.Elegir([]).Should().BeNull();
    }

    /// <summary>Casos que un orden por los bytes en memoria de .NET (little-endian, ToByteArray() sin bigEndian) invertiría respecto al de uuid.</summary>
    [Theory]
    [InlineData("80000000-0000-0000-0000-000000000000", "7fffffff-ffff-ffff-ffff-ffffffffffff")]
    [InlineData("01000000-0000-0000-0000-000000000000", "00ffffff-ffff-ffff-ffff-ffffffffffff")]
    [InlineData("00000000-0100-0000-0000-000000000000", "00000000-00ff-ffff-ffff-ffffffffffff")]
    [InlineData("00000000-0000-0100-0000-000000000000", "00000000-0000-00ff-ffff-ffffffffffff")]
    [InlineData("00000000-0000-0000-0100-000000000000", "00000000-0000-0000-00ff-ffffffffffff")]
    [InlineData("00000000-0000-0000-0000-010000000000", "00000000-0000-0000-0000-00ffffffffff")]
    public void El_orden_por_Id_coincide_con_el_de_uuid_de_PostgreSQL(string mayorTexto, string menorTexto)
    {
        var mayor = Guid.Parse(mayorTexto);
        var menor = Guid.Parse(menorTexto);

        // PostgreSQL compara el uuid byte a byte sobre su forma textual (big-endian): equivale al orden ordinal del hex.
        string.CompareOrdinal(mayor.ToString("N"), menor.ToString("N")).Should().BePositive();
        UltimoMensajeEntrante.CompararComoPostgres(mayor, menor).Should().BePositive();
        UltimoMensajeEntrante.CompararComoPostgres(menor, mayor).Should().BeNegative();

        var conversacion = new Conversacion("Hilo");
        Entrante(conversacion, menor, "menor@x.com", Fecha);
        Entrante(conversacion, mayor, "mayor@x.com", Fecha);
        UltimoMensajeEntrante.Elegir(conversacion.Mensajes)!.Remitente.Should().Be("mayor@x.com");
    }

    /// <summary>
    /// Los dos órdenes de inserción: con el menor primero, un «último» sin desempate (orden estable por FechaUtc) elegiría
    /// al menor, así que este caso mata la reversión. El par invierte además el orden por bytes little-endian.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task El_envio_responde_al_remitente_del_entrante_con_Id_mayor_cuando_empatan_en_FechaUtc(bool menorPrimero)
    {
        var conexion = new ConexionIntegracion("cae@cliente.com", "Buzón CAE").Verificada();
        var conversacion = new Conversacion("Hilo");
        conversacion.AsociarConexion(conexion.Id, "graph-thread-1");
        var mayor = Guid.Parse("80000000-0000-0000-0000-000000000000");
        var menor = Guid.Parse("7fffffff-ffff-ffff-ffff-ffffffffffff");
        foreach (var (id, remitente) in menorPrimero
                     ? new[] { (menor, "menor@x.com"), (mayor, "mayor@x.com") }
                     : new[] { (mayor, "mayor@x.com"), (menor, "menor@x.com") })
            Entrante(conversacion, id, remitente, Fecha);
        var repositorio = new ConversacionRepositorioFalso();
        repositorio.Agregar(conversacion);
        var graphClient = new Microsoft365GraphClientFalso();
        var conexionRepositorio = new ConexionIntegracionRepositorioFalso();
        conexionRepositorio.Agregar(conexion);
        var credencialRepositorio = new CredencialIntegracionRepositorioFalso();
        credencialRepositorio.Agregar(new CredencialIntegracion(conexion.Id, "refresh-token"));
        var handler = new ResponderConversacionCommandHandler(
            repositorio, new ComunicacionesQueryContextFalso(), conexionRepositorio, new AlcanceDatosServiceFalso(), graphClient,
            new AccesoGraphService(credencialRepositorio, graphClient), new FileStorageServiceFalso(), new FileStorageServiceFalso().ConApunte(),
            Options.Create(new ComunicacionesRemitenteOptions()), new UnitOfWorkFalso(),
            NullLogger<ResponderConversacionCommandHandler>.Instance, new RegistroExportacionFalso(), new DescarteCambiosPendientesFalso(), MemoriasDePrueba.Crear(), new ActorAuditoriaFijoFalso(), new TenantActualFijoFalso(), new CaeManager.Application.Tests.Clientes.TransaccionDeComandoFalsa());

        var resultado = await handler.Handle(
            new ResponderConversacionCommand(conversacion.Id, "<p>Respuesta</p>", conversacion.Version), CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue();
        graphClient.UltimoMensajeExternoIdRespondido.Should().Be("ext-mayor@x.com");
    }
}
