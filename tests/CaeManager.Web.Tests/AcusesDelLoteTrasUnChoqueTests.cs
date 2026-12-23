using System.Reflection;
using CaeManager.Application.Common;
using CaeManager.Application.Comunicaciones;
using CaeManager.Application.Integraciones;
using CaeManager.Domain.Common;
using CaeManager.Domain.Comunicaciones;
using CaeManager.Domain.Integraciones;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using CaeManager.Infrastructure.Persistence.Repositories;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace CaeManager.Web.Tests;

/// <summary>
/// Un lote de acuses en el que el registro del primero choca. Registrarlo suelta todo el contexto, y con él la conversación y
/// la conexión del segundo: solo con el <see cref="CaeManagerDbContext"/> real se ve si su acuse, que sale, queda guardado.
/// </summary>
public class AcusesDelLoteTrasUnChoqueTests : HiloReasignadoEnOtroCircuito
{
    private readonly IMicrosoft365GraphClient _graph = DispatchProxy.Create<IMicrosoft365GraphClient, GraphQueAnotaDestinos>();

    private GraphQueAnotaDestinos Graph => (GraphQueAnotaDestinos)(object)_graph;

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task El_segundo_acuse_sale_y_queda_registrado_y_el_primero_no_se_envia_dos_veces(bool chocaElPrimero)
    {
        var (conexionId, otroHiloId) = await SembrarLoteAsync();
        await using var circuito = CrearContexto(_tenant);
        var lote = await CargarLoteAsync(circuito, conexionId, otroHiloId);
        Graph.AlAceptar = async () =>
        {
            if (chocaElPrimero && Graph.Aceptados == 1)
                await RecibirDesdeOtroCircuitoAsync();
        };

        await Servicio(circuito).EnviarAsync(lote, CancellationToken.None);

        Graph.Respondidos.Should().Equal(["msg-1", "msg-2"], "una respuesta por hilo");
        circuito.ChangeTracker.HasChanges().Should().BeFalse("no queda nada pendiente");
        await using var comprobacion = CrearContexto(_tenant);
        var acuses = await comprobacion.Mensajes.Where(m => m.Direccion == DireccionMensaje.Saliente).ToListAsync();
        acuses.Select(m => m.ConversacionId).Should().BeEquivalentTo([_conversacionId, otroHiloId], "cada acuse que sale consta una vez");
        acuses.Should().AllSatisfy(m => m.EsAutomatico.Should().BeTrue());
        (await comprobacion.Mensajes.CountAsync(m => m.ConversacionId == _conversacionId && m.Direccion == DireccionMensaje.Entrante))
            .Should().Be(chocaElPrimero ? 2 : 1, "control: el correo que provoca el choque se conserva");
    }

    /// <summary>El segundo se decide con la conexión guardada, no con la que cargó la ingesta.</summary>
    [Fact]
    public async Task Si_mientras_sale_el_primero_el_buzon_deja_de_enviar_acuses_el_segundo_no_sale()
    {
        var (conexionId, otroHiloId) = await SembrarLoteAsync();
        await using var circuito = CrearContexto(_tenant);
        var lote = await CargarLoteAsync(circuito, conexionId, otroHiloId);
        Graph.AlAceptar = async () =>
        {
            await using var otro = CrearContexto(_tenant);
            (await otro.ConexionesIntegracion.SingleAsync(c => c.Id == conexionId)).FijarAcuseAutomatico(false);
            await otro.SaveChangesAsync();
        };

        await Servicio(circuito).EnviarAsync(lote, CancellationToken.None);

        Graph.Respondidos.Should().Equal("msg-1");
        await using var comprobacion = CrearContexto(_tenant);
        (await comprobacion.Mensajes.SingleAsync(m => m.Direccion == DireccionMensaje.Saliente)).ConversacionId.Should().Be(_conversacionId);
    }

    /// <summary>
    /// Los tres guardados que comparan la versión chocan y el acuse consta con el que no la compara. Quien cargó la conversación
    /// antes no sabe que está: tiene que chocar, aunque la fecha del último mensaje, que ya era posterior, no haya cambiado.
    /// </summary>
    [Fact]
    public async Task El_acuse_que_consta_en_el_ultimo_intento_hace_chocar_a_quien_tenia_cargada_la_conversacion()
    {
        var (conexionId, otroHiloId) = await SembrarLoteAsync();
        await using var otraPersona = CrearContexto(_tenant);
        await otraPersona.Conversaciones.Where(c => c.Id == _conversacionId)
            .ExecuteUpdateAsync(s => s.SetProperty(c => c.FechaUltimoMensajeUtc, DateTime.UtcNow.AddDays(1)));
        Conversacion? cargada = null;
        var guardados = 0;
        await using var circuito = CrearContexto(new TenantActualAmbiental { TenantId = _tenant }, [new AlGuardar(async () =>
        {
            if (Graph.Aceptados == 0 || ++guardados > 3)
                return;
            await using (var otro = CrearContexto(_tenant))
            {
                (await otro.Conversaciones.SingleAsync(c => c.Id == _conversacionId)).Asignar(Guid.NewGuid());
                await otro.SaveChangesAsync();
            }

            otraPersona.ChangeTracker.Clear();
            cargada = await otraPersona.Conversaciones.SingleAsync(c => c.Id == _conversacionId);
        })], []);
        var lote = await CargarLoteAsync(circuito, conexionId, otroHiloId);

        await Servicio(circuito).EnviarAsync([lote[0]], CancellationToken.None);

        guardados.Should().Be(4, "control del instrumento: tres comparan la versión y el último no");
        Graph.Respondidos.Should().Equal(["msg-1"], "el acuse no se repite");
        await using var comprobacion = CrearContexto(_tenant);
        (await comprobacion.Mensajes.CountAsync(m => m.ConversacionId == _conversacionId && m.Direccion == DireccionMensaje.Saliente)).Should().Be(1);
        cargada!.Asignar(Guid.NewGuid());
        var guardar = () => otraPersona.SaveChangesAsync();
        await guardar.Should().ThrowAsync<DbUpdateConcurrencyException>("se decidió sin conocer el acuse que ahora consta");
    }

    private AcuseAutomaticoBuzonService Servicio(CaeManagerDbContext circuito) => Servicio(circuito, _tenant, _graph);

    internal static AcuseAutomaticoBuzonService Servicio(CaeManagerDbContext circuito, Guid tenantId, IMicrosoft365GraphClient graph) => new(
        new ConversacionRepository(circuito), new ConexionIntegracionRepository(circuito), graph,
        new AccesoGraphService(new CredencialIntegracionRepository(circuito), graph), new SinRegistroDeSalida(), circuito,
        new SinActor(),
        new RegistroAcuseEnviado(new ConversacionRepository(circuito), circuito, circuito, circuito, new SinActor(),
            new TenantActualAmbiental { TenantId = tenantId }, new TransaccionDeComando(circuito), NullLogger<RegistroAcuseEnviado>.Instance),
        NullLogger<AcuseAutomaticoBuzonService>.Instance);

    /// <summary>No es una entidad: en PostgreSQL la crea su migración.</summary>
    internal static Task CrearTablaDeReservasAsync(CaeManagerDbContext contexto) => contexto.Database.ExecuteSqlRawAsync("""
        CREATE TABLE "ReservasAcuseBuzon" (
            "TenantId" TEXT NOT NULL, "ConexionIntegracionId" TEXT NOT NULL, "HuellaRemitente" TEXT NOT NULL, "ReservadaEnUtc" TEXT NOT NULL,
            PRIMARY KEY ("TenantId", "ConexionIntegracionId", "HuellaRemitente"))
        """);

    /// <summary>Como los deja la ingesta: todo rastreado en el mismo contexto que envía.</summary>
    private async Task<AcusePendiente[]> CargarLoteAsync(CaeManagerDbContext circuito, Guid conexionId, Guid otroHiloId)
    {
        var conexion = await circuito.ConexionesIntegracion.SingleAsync(c => c.Id == conexionId);
        var repositorio = new ConversacionRepository(circuito);
        return
        [
            new(conexion, (await repositorio.ObtenerPorIdAsync(_conversacionId))!, "msg-1", "contacto@ejemplo.es"),
            new(conexion, (await repositorio.ObtenerPorIdAsync(otroHiloId))!, "msg-2", "otra@ejemplo.es")
        ];
    }

    private async Task<(Guid ConexionId, Guid OtroHiloId)> SembrarLoteAsync()
    {
        await using var siembra = CrearContexto(_tenant);
        await CrearTablaDeReservasAsync(siembra);
        var buzon = new ConexionIntegracion("cae@ejemplo.es", "Buzón CAE");
        buzon.FijarIdentidadBuzon("identidad-cae");
        buzon.MarcarIdentidadVerificada(DateTime.UtcNow);
        buzon.FijarAcuseAutomatico(true);
        (await siembra.Conversaciones.SingleAsync(c => c.Id == _conversacionId)).AsociarConexion(buzon.Id, "hilo-1");
        var otroHilo = new Conversacion("Otro hilo", _clienteEmpresarialEnCartera);
        otroHilo.AsociarConexion(buzon.Id, "hilo-2");
        otroHilo.AgregarMensaje(DireccionMensaje.Entrante, CanalConversacion.Correo, "otra@ejemplo.es", "Hola", mensajeExternoId: "msg-2");
        siembra.AddRange(buzon, new CredencialIntegracion(buzon.Id, "refresco-inicial"), otroHilo);
        await siembra.SaveChangesAsync();
        return (buzon.Id, otroHilo.Id);
    }

    private async Task RecibirDesdeOtroCircuitoAsync()
    {
        await using var otro = CrearContexto(_tenant);
        (await new ConversacionRepository(otro).ObtenerPorIdAsync(_conversacionId))!.AgregarMensaje(
            DireccionMensaje.Entrante, CanalConversacion.Correo, "contacto@ejemplo.es", "Otro correo", mensajeExternoId: "msg-3");
        await otro.SaveChangesAsync();
    }

    public class GraphQueAnotaDestinos : EnviosConCambiosPendientesTests.Proveedor
    {
        /// <summary>A qué correo responde cada envío, en orden.</summary>
        public List<string> Respondidos { get; } = [];

        protected override object? Invoke(MethodInfo? metodo, object?[]? argumentos)
        {
            if (metodo!.Name == nameof(IMicrosoft365GraphClient.EnviarRespuestaAsync))
                Respondidos.Add(argumentos!.OfType<string>().ElementAt(1));
            return base.Invoke(metodo, argumentos);
        }
    }

    private sealed class SinRegistroDeSalida : IRegistroExportacionService
    {
        public Task RegistrarAsync(
            string entidadTipo, int filas, IReadOnlyDictionary<string, string> criterios, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;
    }

    private sealed class SinActor : IActorAuditoria
    {
        public Task<ActorAuditoria> ObtenerAsync() => Task.FromResult(ActorAuditoria.SinResolver);

        public ActorAuditoria? ObtenerSiYaEstaResuelto() => ActorAuditoria.SinResolver;
    }
}