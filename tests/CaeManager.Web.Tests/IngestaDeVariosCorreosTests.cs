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
    private IResolucionParticipanteConversacionService _participantes = Doble.De<IResolucionParticipanteConversacionService>();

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

    /// <summary>El almacén no es cosa de un correo: los que traen archivos esperan al próximo intento y entran con ellos.</summary>
    [Fact]
    public async Task Si_falla_el_almacen_los_correos_con_archivos_esperan_y_entran_completos_al_proximo_intento()
    {
        await SembrarBuzonAsync();
        Graph.Entrega(ConArchivos("msg-1", "a"), ConArchivos("msg-2", "b"), Correo("msg-3", "hilo-1"));

        var ingesta = await IngerirAsync(new Almacen { Caido = true });

        Graph.Descargados.Should().Equal(["a"], "con el almacén caído no se descargan los demás");
        ingesta.AcusesPendientes.Select(a => a.MensajeExternoId).Should().Equal("msg-3");
        await ComprobarAsync(EstadoEventoWebhook.Pendiente, avisos: 0, ("msg-3", ""));

        await IngerirAsync(new Almacen());
        await ComprobarAsync(EstadoEventoWebhook.Completado, avisos: 0, ("msg-1", "a"), ("msg-2", "b"), ("msg-3", ""));
    }

    /// <summary>Un archivo que Microsoft 365 no entrega hoy puede entregarse luego; lo ya guardado de ese correo se borra.</summary>
    [Fact]
    public async Task Si_un_archivo_no_se_puede_descargar_espera_su_correo_y_no_los_demas()
    {
        await SembrarBuzonAsync();
        Graph.Entrega(ConArchivos("msg-1", "a", "b"), ConArchivos("msg-2", "c"));
        Graph.Fallos["b"] = "Integraciones.Microsoft365.ErrorApi";
        var almacen = new Almacen();

        var ingesta = await IngerirAsync(almacen);

        almacen.Guardados.Should().ContainSingle().Which.Should().EndWith("c");
        ingesta.ArchivosGuardados.Should().Equal(almacen.Guardados);
        await ComprobarAsync(EstadoEventoWebhook.Pendiente, avisos: 0, ("msg-2", "c"));

        Graph.Fallos.Clear();
        await IngerirAsync(almacen);
        await ComprobarAsync(EstadoEventoWebhook.Completado, avisos: 0, ("msg-1", "a b"), ("msg-2", "c"));
        almacen.Guardados.Should().HaveCount(3);
    }

    /// <summary>Un archivo no debe perder el mensaje: en el último intento entra con lo que haya, y consta que falta algo.</summary>
    [Theory]
    [InlineData(true, "")]
    [InlineData(false, "a")]
    public async Task En_el_ultimo_intento_el_correo_entra_con_lo_que_se_pudo_guardar_y_un_aviso(bool almacenCaido, string guardados)
    {
        await SembrarBuzonAsync();
        Graph.Entrega(ConArchivos("msg-1", "a", "b"));
        if (!almacenCaido)
            Graph.Fallos["b"] = "Integraciones.Microsoft365.ErrorApi";
        for (var intento = 1; intento < EventoWebhook.MaximoIntentos; intento++)
        {
            await IngerirAsync(new Almacen { Caido = almacenCaido });
            await ComprobarAsync(EstadoEventoWebhook.Pendiente, avisos: 0);
        }

        Graph.Descargados.Clear();
        var ingesta = await IngerirAsync(new Almacen { Caido = almacenCaido });

        Graph.Descargados.Should().Equal(["a", "b"], "en el último se prueba con cada uno");
        ingesta.AcusesPendientes.Should().ContainSingle();
        await ComprobarAsync(EstadoEventoWebhook.Completado, avisos: 1, ("msg-1", guardados));
        await using var lectura = CrearContexto(_tenant);
        var mensaje = await lectura.Mensajes.SingleAsync(m => m.MensajeExternoId == "msg-1");
        var aviso = await lectura.EventosConversacion.SingleAsync();
        (aviso.Tipo, aviso.ReferenciaId, aviso.ConversacionId)
            .Should().Be((TipoEventoConversacion.AdjuntosSinGuardar, mensaje.Id, mensaje.ConversacionId));
    }

    /// <summary>Si repetirlo no sirve, el correo entra a la primera, con un solo aviso aunque falten varios archivos.</summary>
    [Fact]
    public async Task Un_archivo_que_no_se_podra_guardar_nunca_no_retrasa_su_correo()
    {
        await SembrarBuzonAsync();
        var correo = ConArchivos("msg-1", "a", "b", "c", "d");
        Graph.Entrega(correo with
        {
            Adjuntos = [.. correo.Adjuntos.Select(a => a.AdjuntoExternoId == "a" ? a with { TamanoBytes = LimitesAdjuntosCorreo.TamanoMaximoDescargaBytes + 1 } : a)]
        });
        Graph.Fallos["b"] = CodigosErrorMicrosoft365.AdjuntoDemasiadoGrande;
        Graph.Fallos["c"] = CodigosErrorMicrosoft365.AdjuntoNoDescargable;

        await IngerirAsync(new Almacen());

        Graph.Descargados.Should().Equal("b", "c", "d");
        await ComprobarAsync(EstadoEventoWebhook.Completado, avisos: 1, ("msg-1", "d"));
    }

    /// <summary>La espera por otro correo no gasta intentos: pasado el plazo, los archivos que faltan no retienen más al suyo.</summary>
    [Fact]
    public async Task Un_correo_no_espera_sin_limite_a_sus_archivos_porque_otro_del_evento_siga_incompleto()
    {
        await SembrarBuzonAsync();
        Graph.Entrega(Correo("msg-incompleto", "hilo-2"), ConArchivos("msg-1", "a"));
        Graph.Fallos["msg-incompleto"] = CodigosErrorMicrosoft365.MensajeIncompleto;
        Graph.Fallos["a"] = "Integraciones.Microsoft365.ErrorApi";

        await IngerirAsync();
        await ComprobarAsync(EstadoEventoWebhook.Pendiente, avisos: 0);
        await IngerirAsync();
        await ComprobarAsync(EstadoEventoWebhook.Pendiente, avisos: 0);

        await PasarElPlazoAsync();

        await IngerirAsync();
        await ComprobarAsync(EstadoEventoWebhook.Pendiente, avisos: 1, ("msg-1", ""));
    }

    /// <summary>El plazo cuenta para archivos ya intentados: un correo que no se pudo leer antes conserva todos sus intentos.</summary>
    [Theory]
    [InlineData(CodigosErrorMicrosoft365.BuzonNoEncontrado)]
    [InlineData(CodigosErrorMicrosoft365.MensajeIncompleto)]
    public async Task Un_correo_que_tardo_en_poder_leerse_no_pierde_los_reintentos_de_sus_archivos(string espera)
    {
        await SembrarBuzonAsync();
        Graph.Entrega(ConArchivos("msg-1", "a"));
        Graph.Fallos["msg-1"] = espera;
        await IngerirAsync();
        await PasarElPlazoAsync();

        Graph.Fallos.Clear();
        Graph.Fallos["a"] = "Integraciones.Microsoft365.ErrorApi";
        await IngerirAsync();
        await ComprobarAsync(EstadoEventoWebhook.Pendiente, avisos: 0);

        Graph.Fallos.Clear();
        await IngerirAsync();
        await ComprobarAsync(EstadoEventoWebhook.Completado, avisos: 0, ("msg-1", "a"));
    }

    private async Task PasarElPlazoAsync()
    {
        await using var contexto = CrearContexto(_tenant);
        var recibido = DateTime.UtcNow - IngestaWebhookService.PlazoCorreoEntero;
        await contexto.EventosWebhook.ExecuteUpdateAsync(e => e.SetProperty(x => x.FechaRecepcionUtc, recibido));
    }

    /// <summary>
    /// Un correo entra con todo lo suyo o espera: guardado a medias, el reintento lo descartaría por duplicado. Los demás del
    /// aviso, también los del mismo hilo, entran sin él y con su acuse.
    /// </summary>
    [Fact]
    public async Task Un_correo_que_falla_a_medias_entra_entero_al_proximo_intento_y_no_frena_a_los_demas()
    {
        await SembrarBuzonAsync();
        Graph.Entrega(ConArchivos("msg-1", "a"), DeOtraPersona("msg-2", "b"), Correo("msg-3", "hilo-3"));
        _participantes = new ParticipantesCaidos();
        var almacen = new Almacen();

        var ingesta = await IngerirAsync(almacen);

        await ComprobarAsync(EstadoEventoWebhook.Pendiente, avisos: 0, ("msg-1", "a"), ("msg-3", ""));
        ingesta.AcusesPendientes.Select(a => a.MensajeExternoId).Should().Equal("msg-1", "msg-3");
        almacen.Guardados.Should().ContainSingle("lo que se soltó no queda en el almacén").Which.Should().EndWith("-a");
        ingesta.ArchivosGuardados.Should().Equal(almacen.Guardados);

        _participantes = Doble.De<IResolucionParticipanteConversacionService>();
        await IngerirAsync(almacen);

        await ComprobarAsync(EstadoEventoWebhook.Completado, avisos: 0, ("msg-1", "a"), ("msg-2", "b"), ("msg-3", ""));
        await ComprobarEnteroAsync("msg-2", entero: true);
    }

    /// <summary>En el último intento nadie más leerá el correo: entra con lo que tenga, su aviso incluido, y los siguientes también.</summary>
    [Fact]
    public async Task En_el_ultimo_intento_un_correo_que_falla_a_medias_entra_con_lo_que_tenga()
    {
        await SembrarBuzonAsync();
        Graph.Entrega(DeOtraPersona("msg-1", "a"), Correo("msg-2", "hilo-2"));
        Graph.Fallos["a"] = CodigosErrorMicrosoft365.AdjuntoNoDescargable;
        Graph.Fallos["msg-2"] = "Integraciones.Microsoft365.ErrorApi";
        _participantes = new ParticipantesCaidos();
        for (var intento = 1; intento < EventoWebhook.MaximoIntentos; intento++)
        {
            await IngerirAsync();
            await ComprobarAsync(EstadoEventoWebhook.Pendiente, avisos: 0);
        }

        Graph.Fallos.Remove("msg-2");
        await IngerirAsync();

        await ComprobarAsync(EstadoEventoWebhook.DescartadoDefinitivo, avisos: 1, ("msg-1", ""), ("msg-2", ""));
        await ComprobarEnteroAsync("msg-1", entero: false);
        await using var lectura = CrearContexto(_tenant);
        (await lectura.ConexionesIntegracion.SingleAsync()).HuecoPendienteDesdeUtc.Should().NotBeNull("Conexiones lo avisa");
    }

    /// <summary>La espera por otro correo no gasta intentos: pasado el plazo, el que falla a medias entra con lo que tenga.</summary>
    [Fact]
    public async Task Un_correo_que_falla_a_medias_no_espera_sin_limite_porque_otro_del_evento_siga_incompleto()
    {
        await SembrarBuzonAsync();
        Graph.Entrega(Correo("msg-incompleto", "hilo-2"), DeOtraPersona("msg-1", "a"));
        Graph.Fallos["msg-incompleto"] = CodigosErrorMicrosoft365.MensajeIncompleto;
        _participantes = new ParticipantesCaidos();

        await IngerirAsync();
        await ComprobarAsync(EstadoEventoWebhook.Pendiente, avisos: 0);

        await PasarElPlazoAsync();
        await IngerirAsync();
        await ComprobarAsync(EstadoEventoWebhook.Pendiente, avisos: 0, ("msg-1", "a"));
    }

    private static MensajeGraphDto DeOtraPersona(string id, params string[] archivos) =>
        ConArchivos(id, archivos) with { Participantes = [new("otra@ejemplo.es", RolParticipante.Para)] };

    /// <summary>Lo que se guarda después de incorporar el correo: a quién iba y su clasificación.</summary>
    private async Task ComprobarEnteroAsync(string correo, bool entero)
    {
        await using var lectura = CrearContexto(_tenant);
        var mensaje = await lectura.Mensajes.SingleAsync(m => m.MensajeExternoId == correo);
        (await lectura.Set<ParticipanteConversacion>().AnyAsync(p => p.Email == "otra@ejemplo.es")).Should().Be(entero);
        (await lectura.Set<ClasificacionRuidoMensaje>().AnyAsync(c => c.MensajeId == mensaje.Id)).Should().Be(entero);
    }

    /// <summary>Los archivos van antes que el correo: si este no vale, no quedan sueltos en el almacén.</summary>
    [Fact]
    public async Task Los_archivos_de_un_correo_que_no_se_puede_ingerir_se_borran()
    {
        await SembrarBuzonAsync();
        Graph.Entrega(ConArchivos("msg-malo", "a") with { CuerpoHtml = "" }, ConArchivos("msg-1", "b"));
        var almacen = new Almacen();

        var ingesta = await IngerirAsync(almacen);

        almacen.Guardados.Should().ContainSingle().Which.Should().EndWith("b");
        ingesta.ArchivosGuardados.Should().Equal(almacen.Guardados);
    }

    private static MensajeGraphDto ConArchivos(string id, params string[] archivos) =>
        Correo(id, "hilo-1") with { Adjuntos = [.. archivos.Select(a => new AdjuntoGraphDto(a, a, "application/pdf", 1))] };

    private async Task ComprobarAsync(EstadoEventoWebhook estado, int avisos, params (string Correo, string Archivos)[] correos)
    {
        await using var lectura = CrearContexto(_tenant);
        (await lectura.EventosWebhook.SingleAsync()).Estado.Should().Be(estado);
        (await lectura.EventosConversacion.CountAsync()).Should().Be(avisos);
        (await lectura.Mensajes.Include(m => m.Adjuntos).Where(m => m.MensajeExternoId != null).ToListAsync())
            .Select(m => (m.MensajeExternoId!, string.Join(' ', m.Adjuntos.Select(a => a.NombreArchivo).Order())))
            .Should().BeEquivalentTo(correos);
    }

    private sealed class ParticipantesCaidos : IResolucionParticipanteConversacionService
    {
        public Task<(TipoParticipanteOrigen TipoOrigen, Guid? EntidadRelacionadaId)> ResolverAsync(
            string email, Guid? clienteId, CancellationToken cancellationToken = default) => throw new TimeoutException();
    }

    private sealed class Almacen : IFileStorageService
    {
        private int _clave;

        public bool Caido { get; init; }
        public List<string> Guardados { get; } = [];

        public Task<string> GuardarAsync(Stream contenido, string nombreArchivoOriginal, CancellationToken cancellationToken = default)
        {
            if (Caido)
                throw new IOException("Almacén caído.");
            Guardados.Add($"{++_clave}-{nombreArchivoOriginal}");
            return Task.FromResult(Guardados[^1]);
        }

        public Task EliminarAsync(string identificador, CancellationToken cancellationToken = default)
        {
            Guardados.Remove(identificador);
            return Task.CompletedTask;
        }

        public Task<Stream> AbrirAsync(string identificador, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private static MensajeGraphDto Correo(string id, string hilo, int minutos = 0, string cuerpo = "Hola") => new(
        id, hilo, "Consulta", "contacto@ejemplo.es", cuerpo, Fecha.AddMinutes(minutos), [], [],
        [new("Authentication-Results", "mx.ejemplo.es; dmarc=pass header.from=ejemplo.es")]);

    private static string Correos(Conversacion hilo) => string.Join(' ', hilo.Mensajes.Select(m => m.MensajeExternoId).Order());

    private Task<List<Conversacion>> HilosAsync(CaeManagerDbContext contexto) => contexto.Conversaciones
        .Include(c => c.Mensajes).Where(c => c.ConexionIntegracionId == _buzonId).ToListAsync();

    /// <summary>Como el servicio en segundo plano: un contexto por ingesta y, tras el reclamo, un único guardado al final.</summary>
    private async Task<IngestaWebhookService> IngerirAsync(IFileStorageService? almacen = null)
    {
        await using var contexto = CrearContexto(new TenantActualAmbiental { TenantId = _tenant });
        var evento = await contexto.EventosWebhook.SingleAsync();
        evento.MarcarEnProceso();
        await contexto.SaveChangesAsync(); // el reclamo se confirma antes de ingerir.
        var ingesta = Ingesta(contexto, almacen ?? new Almacen());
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
        _participantes,
        Doble.De<IResolucionProveedorPlataformaCaeService>((IReadOnlyList<ProveedorPlataformaCaeCandidatoDto>)(_plataforma is null ? [] : [_plataforma])),
        new ClasificacionRuidoMensajeRepository(contexto),
        new ClasificacionRuidoMensajeService(contexto, contexto, new ClasificacionRuidoDetalleGestionRepository(contexto),
            new UltimoResumenNotificacionPlataformaRepository(contexto)),
        new RelevanciaCaeService(this, new ClasificacionRelevanciaCaeRepository(contexto), Doble.De<IInstruccionTratamientoIaService>(true),
            new TenantActualAmbiental { TenantId = _tenant }, NullLogger<RelevanciaCaeService>.Instance),
        SinEfecto.De<IAlertaCriticaService>(), NullLogger<IngestaWebhookService>.Instance, SinEfecto.De<IIntencionConversacionService>(),
        elegibilidadResponsable: null!, contexto, new EventoWebhookRepository(contexto));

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

        /// <summary>Cada archivo pedido, en orden.</summary>
        public List<string> Descargados { get; } = [];

        /// <summary>El código de error con que responde a un correo o a un archivo.</summary>
        public Dictionary<string, string> Fallos { get; } = [];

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
                    return Task.FromResult(Fallos.TryGetValue(id, out var fallo)
                        ? Result.Fallo<MensajeGraphDto>(Error.Crear(fallo, "No se pudo leer."))
                        : Result.Exito(_correos.First(c => c.MensajeExternoId == id)));
                case nameof(IMicrosoft365GraphClient.ObtenerContenidoAdjuntoAsync):
                    var adjuntoId = argumentos!.OfType<string>().Last();
                    Descargados.Add(adjuntoId);
                    return Task.FromResult(Fallos.TryGetValue(adjuntoId, out var codigo)
                        ? Result.Fallo<byte[]>(Error.Crear(codigo, "No se pudo descargar."))
                        : Result.Exito(new byte[] { 1 }));
                default:
                    return base.Invoke(metodo, argumentos);
            }
        }
    }
}
