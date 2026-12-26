using System.Reflection;
using CaeManager.Application.Common;
using CaeManager.Application.Comunicaciones;
using CaeManager.Application.Comunicaciones.Deteccion;
using CaeManager.Application.Cumplimiento;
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
using Doble = CaeManager.Web.Tests.LecturasTrasUnCambioDeOtroCircuitoTests.Doble;
using SinEfecto = CaeManager.Web.Tests.IngestaEnUnaConversacionCargadaTests.SinEfecto;

namespace CaeManager.Web.Tests;

/// <summary>
/// Un evento de Microsoft 365 con varios correos, que se guardan juntos. Con el <see cref="CaeManagerDbContext"/> real y los
/// índices únicos del modelo: hasta el guardado, la base no conoce lo que ya se ha ingerido del mismo evento.
/// </summary>
public class IngestaDeVariosCorreosTests : HiloReasignadoEnOtroCircuito, IDeteccionRelevanciaCaeService
{
    private static readonly DateTime Fecha = DateTime.UtcNow.AddMinutes(-30);

    private readonly IMicrosoft365GraphClient _graph = DispatchProxy.Create<IMicrosoft365GraphClient, Buzon>();
    private Guid _buzonId;
    private ProveedorPlataformaCaeCandidatoDto? _plataforma;
    private int _relevanciasEvaluadas;

    private Buzon Graph => (Buzon)(object)_graph;

    [Fact]
    public async Task Los_correos_de_un_hilo_nuevo_quedan_en_una_conversacion_con_un_acuse_y_el_de_otro_hilo_en_la_suya()
    {
        await SembrarBuzonAsync();
        Graph.Entrega(Correo("msg-1", "hilo-1"), Correo("msg-2", "hilo-1", minutos: 5), Correo("msg-3", "hilo-2"));

        var ingesta = await IngerirAsync();

        ingesta.AcusesPendientes.Select(a => a.MensajeExternoId).Should().Equal("msg-1", "msg-3");
        await using var lectura = CrearContexto(_tenant);
        (await lectura.EventosWebhook.SingleAsync()).Estado.Should().Be(EstadoEventoWebhook.Completado);
        var hilos = await HilosAsync(lectura);
        hilos.Select(h => (h.HiloExternoId, Correos(h))).Should().BeEquivalentTo([("hilo-1", "msg-1 msg-2"), ("hilo-2", "msg-3")]);
        hilos.Single(h => h.HiloExternoId == "hilo-1").FechaUltimoMensajeUtc.Should().Be(Fecha.AddMinutes(5));
    }

    /// <summary>El primero en llegar no tiene por qué ser el más antiguo: la conversación enseña la fecha del último.</summary>
    [Fact]
    public async Task Un_correo_anterior_que_llega_despues_no_atrasa_la_conversacion()
    {
        await SembrarBuzonAsync();
        Graph.Entrega(Correo("msg-1", "hilo-1"), Correo("msg-2", "hilo-1", minutos: -60));

        await IngerirAsync();

        await using var lectura = CrearContexto(_tenant);
        var hilo = (await HilosAsync(lectura)).Should().ContainSingle().Subject;
        Correos(hilo).Should().Be("msg-1 msg-2");
        hilo.FechaUltimoMensajeUtc.Should().Be(Fecha);
    }

    [Fact]
    public async Task Un_correo_repetido_en_el_mismo_aviso_consta_una_vez_y_se_lee_una_vez()
    {
        await SembrarBuzonAsync();
        Graph.Entrega(Correo("msg-1", "hilo-1"), Correo("msg-1", "hilo-1"), Correo("msg-2", "hilo-1"));

        await IngerirAsync();

        Graph.Leidos.Should().Equal("msg-1", "msg-2");
        await using var lectura = CrearContexto(_tenant);
        Correos((await HilosAsync(lectura)).Should().ContainSingle().Subject).Should().Be("msg-1 msg-2");
    }

    /// <summary>El automático se queda en la cerrada mientras no haya otra; en cuanto una persona la continúa, va a la nueva.</summary>
    [Fact]
    public async Task Los_correos_de_un_hilo_cerrado_quedan_en_una_sola_continuacion_sin_acuse()
    {
        var cerrada = new Conversacion("Hilo");
        await SembrarBuzonAsync([cerrada]);
        Graph.Entrega(
            Automatico("auto-1"), Correo("msg-1", "hilo-1"), Correo("msg-2", "hilo-1"), Automatico("auto-2"));

        var ingesta = await IngerirAsync();

        ingesta.AcusesPendientes.Should().BeEmpty();
        await using var lectura = CrearContexto(_tenant);
        var hilos = await HilosAsync(lectura);
        hilos.Select(h => (h.ConversacionAnteriorId, Correos(h))).Should().BeEquivalentTo(
            [((Guid?)null, "auto-1"), (cerrada.Id, "auto-2 msg-1 msg-2")]);

        static MensajeGraphDto Automatico(string id) =>
            Correo(id, "hilo-1") with { Cabeceras = [new("Auto-Submitted", "auto-replied")] };
    }

    /// <summary>Un correo que no se puede ingerir se reintenta él; los demás del aviso constan desde el primer intento.</summary>
    [Theory]
    [InlineData("contacto@ejemplo.es", "")]
    [InlineData("con\0tacto@ejemplo.es", "Hola")]
    [InlineData(null, "Hola")]
    public async Task Un_correo_que_no_se_puede_ingerir_no_impide_guardar_los_demas(string? remitente, string cuerpo)
    {
        await SembrarBuzonAsync();
        var malo = Correo("msg-malo", "hilo-1", cuerpo: cuerpo) with { Remitente = remitente ?? new string('a', 320) + "@ejemplo.es" };
        Graph.Entrega(malo, Correo("msg-1", "hilo-1"), Correo("msg-2", "hilo-2"));

        var ingesta = await IngerirAsync();

        ingesta.AcusesPendientes.Select(a => a.MensajeExternoId).Should().Equal("msg-1", "msg-2");
        await ComprobarAsync(intentos: 1);

        (await IngerirAsync()).AcusesPendientes.Should().BeEmpty("los acuses de los demás ya salieron");
        await ComprobarAsync(intentos: 2);

        async Task ComprobarAsync(int intentos)
        {
            await using var lectura = CrearContexto(_tenant);
            (await HilosAsync(lectura)).Select(Correos).Should().BeEquivalentTo("msg-1", "msg-2");
            var evento = await lectura.EventosWebhook.SingleAsync();
            evento.Estado.Should().Be(EstadoEventoWebhook.Pendiente);
            evento.Intentos.Should().Be(intentos);
        }
    }

    [Fact]
    public async Task Lo_que_la_base_no_admite_en_un_correo_se_sustituye_o_se_deja_fuera()
    {
        await SembrarBuzonAsync();
        Graph.Entrega(Correo("msg-1", "hilo-1", cuerpo: "Ho\0la") with
        {
            Asunto = "Con\0sulta",
            Participantes = [new(new string('a', 320) + "@ejemplo.es", RolParticipante.Para), new("a\0@ejemplo.es", RolParticipante.Cc)]
        });

        await IngerirAsync();

        await using var lectura = CrearContexto(_tenant);
        var hilo = (await HilosAsync(lectura)).Should().ContainSingle().Subject;
        hilo.Asunto.Should().Be("Con\uFFFDsulta");
        hilo.Mensajes.Single().CuerpoHtml.Should().Be("Ho\uFFFDla");
        (await lectura.EventosWebhook.SingleAsync()).Estado.Should().Be(EstadoEventoWebhook.Completado);
    }

    /// <summary>La relevancia CAE es una por conversación, y se vuelve a evaluar con cada correo mientras no sea accionable.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Los_correos_de_un_hilo_con_Cliente_empresarial_dejan_una_clasificacion_de_relevancia(bool hiloCerrado)
    {
        await SembrarBuzonAsync(hiloCerrado ? [new Conversacion("Hilo", _clienteEmpresarialEnCartera)] : [], hiloCerrado ? null : _clienteEmpresarialEnCartera);
        Graph.Entrega(Correo("msg-1", "hilo-1"), Correo("msg-2", "hilo-1"));

        await IngerirAsync();

        await using var lectura = CrearContexto(_tenant);
        var hilo = (await HilosAsync(lectura)).Single(h => h.Estado != EstadoConversacion.Cerrada);
        Correos(hilo).Should().Be("msg-1 msg-2");
        (await lectura.ClasificacionesRelevanciaCae.SingleAsync()).ConversacionId.Should().Be(hilo.Id);
        _relevanciasEvaluadas.Should().Be(2);
    }

    /// <summary>Del resumen de una Plataforma CAE se guarda el último por Cliente empresarial; el que lo repite no aporta nada.</summary>
    [Fact]
    public async Task Dos_resumenes_de_una_Plataforma_CAE_en_un_aviso_dejan_uno_y_el_repetido_se_marca()
    {
        await SembrarBuzonAsync([], _clienteEmpresarialEnCartera);
        _plataforma = new(Guid.NewGuid(), "Plataforma", true);
        Graph.Entrega(Correo("msg-1", "hilo-1"), Correo("msg-2", "hilo-2"));

        await IngerirAsync();

        await using var lectura = CrearContexto(_tenant);
        (await lectura.UltimosResumenesNotificacionPlataforma.SingleAsync()).ProveedorPlataformaCaeId.Should().Be(_plataforma.Id);
        (await lectura.ClasificacionesRuidoMensaje.Select(c => c.Motivo).ToListAsync())
            .Should().ContainSingle(m => m == MotivoRuidoMensaje.ResumenSinCambios).And.Subject.Should().HaveCount(2);
    }

    /// <summary>El almacén no es cosa de un correo: los siguientes esperan al próximo intento y entran con sus adjuntos.</summary>
    [Fact]
    public async Task Si_falla_el_almacen_de_archivos_los_correos_siguientes_esperan_al_proximo_intento()
    {
        await SembrarBuzonAsync();
        AdjuntoGraphDto[] adjuntos = [new("adjunto-1", "informe.pdf", "application/pdf", 1)];
        Graph.Entrega(Correo("msg-1", "hilo-1") with { Adjuntos = adjuntos }, Correo("msg-2", "hilo-1") with { Adjuntos = adjuntos });

        await IngerirAsync(almacenCaido: true);

        Graph.Leidos.Should().Equal("msg-1");
        await IngerirAsync();
        await using var lectura = CrearContexto(_tenant);
        (await lectura.Mensajes.Include(m => m.Adjuntos).SingleAsync(m => m.MensajeExternoId == "msg-2")).Adjuntos.Should().ContainSingle();
        (await lectura.EventosWebhook.SingleAsync()).Estado.Should().Be(EstadoEventoWebhook.Completado);
    }

    /// <summary>Conectar de nuevo un buzón crea otra conexión: lo que entró por la anterior se salta y lo demás se guarda.</summary>
    [Theory]
    [InlineData("identidad-cae", "antes@ejemplo.es")]
    [InlineData(null, "CAE@ejemplo.es")]
    public async Task Un_correo_que_ya_entro_por_otra_conexion_del_mismo_buzon_no_se_repite(string? identidad, string direccion)
    {
        await SembrarBuzonAsync();
        var anteriorId = await SembrarConexionConCorreoAsync(identidad, direccion, "msg-1");
        Graph.Entrega(Correo("msg-1", "hilo-1"), Correo("msg-2", "hilo-2"));

        var ingesta = await IngerirAsync();

        Graph.Leidos.Should().Equal("msg-2");
        ingesta.AcusesPendientes.Select(a => a.MensajeExternoId).Should().Equal("msg-2");
        await using var lectura = CrearContexto(_tenant);
        (await HilosAsync(lectura)).Select(Correos).Should().Equal("msg-2");
        (await lectura.EventosWebhook.SingleAsync()).Estado.Should().Be(EstadoEventoWebhook.Completado);
        foreach (var conexionId in new[] { _buzonId, anteriorId })
            (await new ConversacionRepository(lectura).ObtenerMensajesExternosExistentesAsync(conexionId, ["msg-1", "msg-2", "msg-3"]))
                .Should().BeEquivalentTo("msg-1", "msg-2");
    }

    /// <summary>Con dos identidades distintas son dos buzones, aunque uno haya tenido la dirección del otro.</summary>
    [Theory]
    [InlineData("otra-identidad", "cae@ejemplo.es")]
    [InlineData(null, "otro@ejemplo.es")]
    public async Task Los_correos_de_otro_buzon_no_cuentan_como_ya_recibidos(string? identidad, string direccion)
    {
        await SembrarBuzonAsync();
        await SembrarConexionConCorreoAsync(identidad, direccion, "msg-1");

        await using var lectura = CrearContexto(_tenant);
        var repositorio = new ConversacionRepository(lectura);
        (await repositorio.ExisteMensajeExternoAsync(_buzonId, "msg-1")).Should().BeFalse();
        (await repositorio.ObtenerMensajesExternosExistentesAsync(_buzonId, ["msg-1"])).Should().BeEmpty();
    }

    private async Task<Guid> SembrarConexionConCorreoAsync(string? identidad, string direccion, string mensajeExternoId)
    {
        await using var siembra = CrearContexto(_tenant);
        var conexion = new ConexionIntegracion(direccion, "Conexión anterior");
        if (identidad is not null)
            conexion.FijarIdentidadBuzon(identidad);
        conexion.Deshabilitar();
        var hilo = new Conversacion("Hilo");
        hilo.AsociarConexion(conexion.Id, "hilo-1");
        hilo.AgregarMensaje(DireccionMensaje.Entrante, CanalConversacion.Correo, "contacto@ejemplo.es", "Hola", Fecha, mensajeExternoId);
        siembra.AddRange(conexion, hilo);
        await siembra.SaveChangesAsync();
        return conexion.Id;
    }

    private static MensajeGraphDto Correo(string id, string hilo, int minutos = 0, string cuerpo = "Hola") => new(
        id, hilo, "Consulta", "contacto@ejemplo.es", cuerpo, Fecha.AddMinutes(minutos), [], [],
        [new("Authentication-Results", "mx.ejemplo.es; dmarc=pass header.from=ejemplo.es")]);

    private static string Correos(Conversacion hilo) => string.Join(' ', hilo.Mensajes.Select(m => m.MensajeExternoId).Order());

    private Task<List<Conversacion>> HilosAsync(CaeManagerDbContext contexto) => contexto.Conversaciones
        .Include(c => c.Mensajes).Where(c => c.ConexionIntegracionId == _buzonId).ToListAsync();

    /// <summary>Como el servicio en segundo plano: un contexto por ingesta y un único guardado al final.</summary>
    private async Task<IngestaWebhookService> IngerirAsync(bool almacenCaido = false)
    {
        await using var contexto = CrearContexto(new TenantActualAmbiental { TenantId = _tenant });
        var evento = await contexto.EventosWebhook.SingleAsync();
        evento.MarcarEnProceso();
        var ingesta = Ingesta(contexto, almacenCaido ? SinEfecto.De<IFileStorageService>() : Doble.De<IFileStorageService>("clave"));
        await ingesta.ProcesarAsync(evento, CancellationToken.None);
        await contexto.SaveChangesAsync();
        return ingesta;
    }

    /// <summary>
    /// Con los servicios reales que guardan una fila por conversación o por Plataforma CAE; lo que proponga la IA lo dice la prueba.
    /// </summary>
    private IngestaWebhookService Ingesta(CaeManagerDbContext contexto, IFileStorageService almacen) => new(
        new ConexionIntegracionRepository(contexto), new ConversacionRepository(contexto), _graph,
        new AccesoGraphService(new CredencialIntegracionRepository(contexto), _graph), almacen,
        SinEfecto.De<ISugerenciaVisitaCorreoService>(),
        Doble.De<ISugerenciaGestionCorreoService>(new ResultadoDeteccionGestionDto(null, new ResumenAgregadoGestionDto(3, 1, 0))),
        Doble.De<IResolucionParticipanteConversacionService>(),
        Doble.De<IResolucionProveedorPlataformaCaeService>((IReadOnlyList<ProveedorPlataformaCaeCandidatoDto>)(_plataforma is null ? [] : [_plataforma])),
        new ClasificacionRuidoMensajeRepository(contexto),
        new ClasificacionRuidoMensajeService(contexto, contexto, new ClasificacionRuidoDetalleGestionRepository(contexto),
            new UltimoResumenNotificacionPlataformaRepository(contexto)),
        new RelevanciaCaeService(this, new ClasificacionRelevanciaCaeRepository(contexto), Doble.De<IInstruccionTratamientoIaService>(true),
            new TenantActualAmbiental { TenantId = _tenant }, NullLogger<RelevanciaCaeService>.Instance),
        SinEfecto.De<IAlertaCriticaService>(), NullLogger<IngestaWebhookService>.Instance, SinEfecto.De<IIntencionConversacionService>(),
        elegibilidadResponsable: null!);

    Task<Result<DeteccionRelevanciaCaeDto>> IDeteccionRelevanciaCaeService.DetectarAsync(string cuerpoConversacion, CancellationToken cancellationToken)
    {
        _relevanciasEvaluadas++;
        return Task.FromResult(Result.Exito(new DeteccionRelevanciaCaeDto(false, "Negociación", 80)));
    }

    private async Task SembrarBuzonAsync(Conversacion[]? cerradas = null, Guid? clienteEmpresarialId = null)
    {
        await using var siembra = CrearContexto(_tenant);
        // Los índices únicos de lo que se guarda con un correo, tal como los define el modelo. Dos tablas no las crea la base común.
        var guion = siembra.Database.GenerateCreateScript();
        foreach (var tabla in new[] { "ClasificacionesRelevanciaCae", "UltimosResumenesNotificacionPlataforma" })
        {
            var inicio = guion.IndexOf($"CREATE TABLE \"{tabla}\"", StringComparison.Ordinal);
            await siembra.Database.ExecuteSqlRawAsync(guion[inicio..(guion.IndexOf("\n);", inicio, StringComparison.Ordinal) + 3)]);
        }

        string[] conIndice =
            ["Conversaciones", "Mensajes", "ClasificacionesRuidoMensaje", "ClasificacionesRelevanciaCae", "UltimosResumenesNotificacionPlataforma"];
        var indices = guion.Split('\n').Where(l => l.StartsWith("CREATE UNIQUE INDEX", StringComparison.Ordinal)
            && !l.Contains("NumeroTicket", StringComparison.Ordinal) // lo pone un disparador de PostgreSQL.
            && conIndice.Any(t => l.Contains($" ON \"{t}\" ", StringComparison.Ordinal))).ToList();
        foreach (var tabla in conIndice)
            indices.Should().Contain(l => l.Contains($" ON \"{tabla}\" ", StringComparison.Ordinal), "control del instrumento");
        foreach (var indice in indices)
            await siembra.Database.ExecuteSqlRawAsync(indice);

        var buzon = new ConexionIntegracion("cae@ejemplo.es", "Buzón CAE", clienteEmpresarialId);
        buzon.FijarIdentidadBuzon("identidad-cae");
        buzon.MarcarIdentidadVerificada(DateTime.UtcNow);
        buzon.FijarAcuseAutomatico(true);
        _buzonId = buzon.Id;
        cerradas ??= [];
        foreach (var hilo in cerradas)
        {
            hilo.AsociarConexion(buzon.Id, "hilo-1");
            hilo.CambiarEstado(EstadoConversacion.Cerrada, DateTime.UtcNow.AddDays(-1));
        }

        siembra.AddRange(cerradas);
        siembra.AddRange(buzon, new CredencialIntegracion(buzon.Id, "refresco-inicial"), new EventoWebhook(buzon.Id, "{}"));
        await siembra.SaveChangesAsync();
    }

    /// <summary>Microsoft 365 con los correos de un aviso, en su orden.</summary>
    public class Buzon : EnviosConCambiosPendientesTests.Proveedor
    {
        private MensajeGraphDto[] _correos = [];

        /// <summary>Cada correo pedido, en orden.</summary>
        public List<string> Leidos { get; } = [];

        public void Entrega(params MensajeGraphDto[] correos) => _correos = correos;

        protected override object? Invoke(MethodInfo? metodo, object?[]? argumentos)
        {
            switch (metodo!.Name)
            {
                case nameof(IMicrosoft365GraphClient.ExtraerMensajeIdsDeNotificacion):
                    return (IReadOnlyList<string>)[.. _correos.Select(c => c.MensajeExternoId)];
                case nameof(IMicrosoft365GraphClient.ObtenerMensajeAsync):
                    var id = argumentos!.OfType<string>().Last();
                    Leidos.Add(id);
                    return Task.FromResult(Result.Exito(_correos.First(c => c.MensajeExternoId == id)));
                case nameof(IMicrosoft365GraphClient.ObtenerContenidoAdjuntoAsync):
                    return Task.FromResult(Result.Exito(new byte[] { 1 }));
                default:
                    return base.Invoke(metodo, argumentos);
            }
        }
    }
}
