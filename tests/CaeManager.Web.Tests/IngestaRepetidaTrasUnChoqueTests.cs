using System.Data.Common;
using System.Reflection;
using CaeManager.Application.Common;
using CaeManager.Application.Integraciones;
using CaeManager.Application.Tenants;
using CaeManager.Domain.Common;
using CaeManager.Domain.Comunicaciones;
using CaeManager.Domain.Integraciones;
using CaeManager.Domain.Tenants;
using CaeManager.Infrastructure.Auditing;
using CaeManager.Infrastructure.Configuracion;
using CaeManager.Infrastructure.Coordinacion;
using CaeManager.Infrastructure.Integraciones;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using CaeManager.Infrastructure.Persistence.Repositories;
using CaeManager.Web.Tests.Coordinacion;
using FluentAssertions;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;
using Xunit;

namespace CaeManager.Web.Tests;

/// <summary>
/// Otra persona cambia la conversación justo cuando se guarda lo ingerido. Se ejecutan los servicios en segundo plano con el
/// <see cref="CaeManagerDbContext"/> real: el choque se repite enseguida, sin esperar a que el evento se dé por estancado, y
/// nada de lo que sale de TALVEG sale dos veces. Tampoco se pierde ni se corta trabajo si el proceso se apaga a mitad, si un
/// evento falla siempre o si no se sabe si un guardado llegó a confirmarse.
/// </summary>
public partial class IngestaRepetidaTrasUnChoqueTests : HiloReasignadoEnOtroCircuito
{
    private const string Telefono = "+34600000000";

    private readonly IMicrosoft365GraphClient _graph = DispatchProxy.Create<IMicrosoft365GraphClient, DosCorreos>();
    private readonly IWhatsAppCloudApiClient _meta = DispatchProxy.Create<IWhatsAppCloudApiClient, UnDocumento>();
    private readonly Almacen _almacen = new();
    private readonly Automatizaciones _automatizaciones = new();
    private CancellationTokenSource _parada = new();
    private Guid _hiloId;
    private Guid _conexionDelHiloId;
    private readonly List<EstadoEventoWebhook> _guardados = [];

    /// <summary>Los errores que registra el servicio en segundo plano.</summary>
    private readonly List<string> _errores = [];

    private bool _noSePuedeAnotarElFallo;
    private int _avisosDeWhatsApp;
    private Func<Task> _alGuardarLoIngerido = () => Task.CompletedTask;

    /// <summary>Con el guardado ya confirmado y antes de que el servicio reciba la respuesta.</summary>
    private Func<Task> _alConfirmarLoIngerido = () => Task.CompletedTask;

    private Action<DbCommand> _antesDeBloquearElEvento = _ => { };
    private bool _noSePuedeAplazar;

    /// <summary>El segundo Tenant propietario del ciclo, en las pruebas que lo necesitan.</summary>
    private Guid? _otroTenant;

    private DosCorreos Graph => (DosCorreos)(object)_graph;

    private UnDocumento Meta => (UnDocumento)(object)_meta;

    /// <summary>
    /// Un aviso de Microsoft 365 con dos correos: el de un hilo que otra persona cambia y el primero de otro hilo, que lleva
    /// acuse. Esperar a que el evento se dé por estancado dejaría ese acuse para mucho después.
    /// </summary>
    [Fact]
    public async Task El_correo_que_choca_se_repite_enseguida_y_el_otro_del_lote_recibe_un_unico_acuse()
    {
        await SembrarBuzonAsync();
        _alGuardarLoIngerido = () => _guardados.Count == 1 ? CambiarElHiloAsync() : Task.CompletedTask;

        await EjecutarUnCicloAsync(ServicioDeCorreo);

        _guardados.Should().HaveCount(2, "control: el primer guardado choca");
        Graph.Respondidos.Should().Equal([DosCorreos.ConAcuse], "un solo acuse, el del hilo nuevo");
        await using var lectura = CrearContexto(_tenant);
        (await IngeridosAsync(lectura)).Should().BeEquivalentTo([DosCorreos.DelHilo, DosCorreos.ConAcuse], "cada correo consta una vez");
        (await lectura.Mensajes.SingleAsync(m => m.Direccion == DireccionMensaje.Saliente)).EsAutomatico.Should().BeTrue();
        var evento = await lectura.EventosWebhook.SingleAsync();
        evento.Estado.Should().Be(EstadoEventoWebhook.Completado);
        evento.Intentos.Should().Be(0, "un choque que se resuelve no gasta un intento");
        _almacen.Subidas.Should().HaveCount(2);
        _almacen.Borradas.Should().Equal([_almacen.Subidas[0]], "lo subido en la ingesta que no se guardó");
        (await lectura.AdjuntosMensaje.SingleAsync()).ArchivoUrl.Should().Be(_almacen.Subidas[1]);
        _automatizaciones.Ejecuciones.Should().Equal(true);
    }

    /// <summary>Agotadas las repeticiones, el camino de siempre: en proceso hasta que se da por estancado, y entonces gasta un intento.</summary>
    [Fact]
    public async Task Si_choca_siempre_se_deja_de_repetir_y_el_evento_queda_en_proceso_sin_acuse()
    {
        await SembrarBuzonAsync();
        _alGuardarLoIngerido = CambiarElHiloAsync;

        await EjecutarUnCicloAsync(ServicioDeCorreo);

        _guardados.Should().HaveCount(IngestaWebhookHostedService.MaximoIngestasPorChoque);
        Graph.Respondidos.Should().BeEmpty("no se confirmó nada");
        _almacen.Subidas.Should().HaveCount(IngestaWebhookHostedService.MaximoIngestasPorChoque);
        _almacen.Borradas.Should().Equal(_almacen.Subidas, "cada ingesta fallida borra lo suyo");
        _automatizaciones.Ejecuciones.Should().Equal(false);
        await using (var lectura = CrearContexto(_tenant))
        {
            (await IngeridosAsync(lectura)).Should().BeEmpty();
            var evento = await lectura.EventosWebhook.SingleAsync();
            evento.Estado.Should().Be(EstadoEventoWebhook.Procesando);
            evento.Intentos.Should().Be(0);
            await lectura.EventosWebhook.ExecuteUpdateAsync(s => s
                .SetProperty(e => e.IniciadoEnUtc, DateTime.UtcNow.AddHours(-1))
                .SetProperty(e => e.Intentos, EventoWebhook.MaximoIntentos - 1));
        }

        _alGuardarLoIngerido = () => Task.CompletedTask;
        await EjecutarUnCicloAsync(ServicioDeCorreo);

        await using var descartado = CrearContexto(_tenant);
        (await descartado.EventosWebhook.SingleAsync()).Estado.Should().Be(EstadoEventoWebhook.DescartadoDefinitivo, "al recuperarlo gasta el último intento");
        (await descartado.ConexionesIntegracion.SingleAsync()).HuecoPendienteDesdeUtc.Should().NotBeNull("el correo perdido se marca");
    }

    [Fact]
    public async Task Un_fallo_del_guardado_que_no_es_un_choque_no_se_repite()
    {
        await SembrarBuzonAsync();
        _alGuardarLoIngerido = () => throw new DbUpdateException("Resultado incierto.");

        await EjecutarUnCicloAsync(ServicioDeCorreo);

        _guardados.Should().ContainSingle();
        Graph.Respondidos.Should().BeEmpty();
        _almacen.Subidas.Should().ContainSingle("control");
        _almacen.Borradas.Should().BeEmpty("no consta que no se guardara");
        _automatizaciones.Ejecuciones.Should().Equal(false);
        await using var lectura = CrearContexto(_tenant);
        (await lectura.EventosWebhook.SingleAsync()).Estado.Should().Be(EstadoEventoWebhook.Procesando);
    }

    /// <summary>Con un correo sin leer, el evento espera a su siguiente intento: repetirlo enseguida se saltaría esa espera.</summary>
    [Fact]
    public async Task Si_Microsoft_365_falla_en_un_correo_del_lote_el_choque_no_se_repite()
    {
        await SembrarBuzonAsync();
        Graph.FallaElSegundo = true;
        _alGuardarLoIngerido = CambiarElHiloAsync;

        await EjecutarUnCicloAsync(ServicioDeCorreo);

        _guardados.Should().Equal([EstadoEventoWebhook.Pendiente], "control: la ingesta no se completó, y se guarda una vez");
        Graph.Recibidos.Should().Be(1);
        _automatizaciones.Ejecuciones.Should().Equal([false], "control: el guardado choca");
        await using var lectura = CrearContexto(_tenant);
        (await lectura.EventosWebhook.SingleAsync()).Estado.Should().Be(EstadoEventoWebhook.Procesando, "lo recupera el camino de siempre");
    }

    /// <summary>Los correos ya pueden entrar: que falte un archivo no los hace esperar a que el evento se dé por estancado.</summary>
    [Fact]
    public async Task Si_solo_falta_un_archivo_el_choque_se_repite_y_los_correos_entran_enseguida()
    {
        await SembrarBuzonAsync();
        Graph.FallaElArchivo = true;
        _alGuardarLoIngerido = () => _guardados.Count == 1 ? CambiarElHiloAsync() : Task.CompletedTask;

        await EjecutarUnCicloAsync(ServicioDeCorreo);

        _guardados.Should().Equal(EstadoEventoWebhook.Pendiente, EstadoEventoWebhook.Pendiente);
        Graph.Respondidos.Should().Equal(DosCorreos.ConAcuse);
        await using var lectura = CrearContexto(_tenant);
        (await IngeridosAsync(lectura)).Should().BeEquivalentTo([DosCorreos.DelHilo, DosCorreos.ConAcuse]);
        var evento = await lectura.EventosWebhook.SingleAsync();
        evento.Estado.Should().Be(EstadoEventoWebhook.Pendiente, "queda completar el archivo");
        evento.Intentos.Should().Be(1);
        (await lectura.EventosConversacion.CountAsync(e => e.Tipo == TipoEventoConversacion.AdjuntosSinGuardar)).Should().Be(1);
    }

    /// <summary>La primera ingesta casi agota el plazo: sin renovarlo, otro proceso recuperaría el evento a mitad de la segunda.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task La_repeticion_tiene_su_propio_plazo_guardado_antes_de_ingerir(bool deWhatsApp)
    {
        if (deWhatsApp)
            await SembrarLineaAsync(conRespuestaDeTriaje: false);
        else
            await SembrarBuzonAsync();
        _alGuardarLoIngerido = async () =>
        {
            if (_guardados.Count > 1)
                return;
            await CambiarElHiloAsync();
            await using var otro = CrearContexto(_tenant);
            await otro.EventosWebhook.ExecuteUpdateAsync(s => s.SetProperty(e => e.IniciadoEnUtc, DateTime.UtcNow.AddMinutes(-14)));
        };
        var alIngerir = new List<EventoWebhook>();
        Graph.AlRecibir = Meta.AlRecibir = () =>
        {
            using var otro = CrearContexto(_tenant);
            alIngerir.Add(otro.EventosWebhook.AsNoTracking().Single());
        };

        await EjecutarUnCicloAsync(deWhatsApp ? ServicioDeWhatsApp : ServicioDeCorreo);

        alIngerir.Should().HaveCount(2, "control: el primer guardado choca");
        alIngerir[1].Estado.Should().Be(EstadoEventoWebhook.Procesando);
        alIngerir[1].IniciadoEnUtc.Should().BeAfter(alIngerir[0].IniciadoEnUtc!.Value, "se renueva y se guarda antes de ingerir");
        alIngerir[1].Intentos.Should().Be(0, "renovarlo no gasta un intento");
        await using var lectura = CrearContexto(_tenant);
        (await lectura.EventosWebhook.SingleAsync()).Estado.Should().Be(EstadoEventoWebhook.Completado);
    }

    /// <summary>Otro proceso da el evento por estancado y lo reclama: vuelve a estar en proceso, pero ya no es de este.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Si_otro_proceso_recupera_el_evento_y_lo_reclama_el_que_choco_no_lo_repite(bool deWhatsApp)
    {
        if (deWhatsApp)
            await SembrarLineaAsync(conRespuestaDeTriaje: false);
        else
            await SembrarBuzonAsync();
        DateTime? reclamadoPorOtro = null;
        _alGuardarLoIngerido = async () =>
        {
            await CambiarElHiloAsync();
            await using var otroProceso = CrearContexto(_tenant);
            var suyo = await otroProceso.EventosWebhook.SingleAsync();
            suyo.RecuperarSiEstancado(TimeSpan.Zero, DateTime.UtcNow.AddMinutes(1));
            suyo.Estado.Should().Be(EstadoEventoWebhook.Pendiente, "control: lo recupera");
            await otroProceso.SaveChangesAsync();
            suyo.MarcarEnProceso();
            await otroProceso.SaveChangesAsync();
            reclamadoPorOtro = suyo.IniciadoEnUtc;
        };

        await EjecutarUnCicloAsync(deWhatsApp ? ServicioDeWhatsApp : ServicioDeCorreo);

        _guardados.Should().ContainSingle();
        (deWhatsApp ? Meta.Recibidos : Graph.Recibidos).Should().Be(1, "lo ingiere quien lo reclamó");
        Graph.Respondidos.Should().BeEmpty();
        _avisosDeWhatsApp.Should().Be(0);
        await using var lectura = CrearContexto(_tenant);
        (await IngeridosAsync(lectura)).Should().BeEmpty();
        var evento = await lectura.EventosWebhook.SingleAsync();
        evento.Estado.Should().Be(EstadoEventoWebhook.Procesando);
        evento.Intentos.Should().Be(1, "el que sumó al recuperarlo");
        evento.IniciadoEnUtc.Should().Be(reclamadoPorOtro, "no se renueva el reclamo de otro");
    }

    /// <summary>Un proceso caído dejó dos eventos a medias. En su propio ciclo no se ingieren: esperan a su siguiente intento.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Los_eventos_estancados_vuelven_a_la_cola_gastando_un_intento(bool deWhatsApp)
    {
        await SembrarDosEstancadosAsync(deWhatsApp);

        await EjecutarUnCicloAsync(deWhatsApp ? ServicioDeWhatsApp : ServicioDeCorreo);

        (deWhatsApp ? Meta.Recibidos : Graph.Recibidos).Should().Be(0);
        await using var lectura = CrearContexto(_tenant);
        (await lectura.EventosWebhook.ToListAsync()).Should().HaveCount(2).And.OnlyContain(e =>
            e.Estado == EstadoEventoWebhook.Pendiente && e.Intentos == 1 && e.IniciadoEnUtc == null && e.SiguienteIntentoEnUtc != null);
    }

    /// <summary>Quien lo tenía renueva su reclamo cuando este proceso ya lo ha dado por candidato, pero aún no lo ha bloqueado.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Un_estancado_que_se_renueva_antes_de_bloquearlo_no_se_recupera_y_el_otro_si(bool deWhatsApp)
    {
        var renovadoId = await SembrarDosEstancadosAsync(deWhatsApp);
        var renovadoEn = DateTime.UtcNow;
        var bloqueos = 0;
        _antesDeBloquearElEvento = bloqueo =>
        {
            if (++bloqueos > 1)
                return;
            // Por la misma conexión y transacción: SQLite no admite otra a la vez.
            using var renovacion = bloqueo.Connection!.CreateCommand();
            renovacion.Transaction = bloqueo.Transaction;
            renovacion.CommandText = """UPDATE "EventosWebhook" SET "IniciadoEnUtc" = @ahora WHERE "Id" = @id""";
            foreach (var (nombre, valor) in new (string, object)[] { ("@ahora", renovadoEn), ("@id", renovadoId) })
            {
                var parametro = renovacion.CreateParameter();
                (parametro.ParameterName, parametro.Value) = (nombre, valor);
                renovacion.Parameters.Add(parametro);
            }

            renovacion.ExecuteNonQuery().Should().Be(1, "control: lo renueva");
        };

        await EjecutarUnCicloAsync(deWhatsApp ? ServicioDeWhatsApp : ServicioDeCorreo);

        bloqueos.Should().Be(2, "control: los dos eran candidatos");
        _guardados.Should().Equal([EstadoEventoWebhook.Pendiente], "solo se guarda el otro");
        await using var lectura = CrearContexto(_tenant);
        var renovado = await lectura.EventosWebhook.SingleAsync(e => e.Id == renovadoId);
        renovado.Estado.Should().Be(EstadoEventoWebhook.Procesando);
        renovado.Intentos.Should().Be(0);
        renovado.IniciadoEnUtc.Should().Be(renovadoEn);
        var otro = await lectura.EventosWebhook.SingleAsync(e => e.Id != renovadoId);
        otro.Estado.Should().Be(EstadoEventoWebhook.Pendiente);
        otro.Intentos.Should().Be(1);
    }

    [Fact]
    public async Task Un_apagado_durante_la_repeticion_devuelve_el_evento_a_la_cola_sin_gastar_un_intento()
    {
        await SembrarBuzonAsync();
        _alGuardarLoIngerido = CambiarElHiloAsync;
        Graph.AlRecibir = () =>
        {
            if (Graph.Recibidos < 2)
                return;
            _parada.Cancel();
            throw new OperationCanceledException(_parada.Token);
        };

        await EjecutarUnCicloAsync(ServicioDeCorreo);

        Graph.Recibidos.Should().Be(2, "control: el apagado llega en la segunda ingesta");
        await using var lectura = CrearContexto(_tenant);
        var evento = await lectura.EventosWebhook.SingleAsync();
        evento.Estado.Should().Be(EstadoEventoWebhook.Pendiente);
        evento.Intentos.Should().Be(0);
        (await IngeridosAsync(lectura)).Should().BeEmpty();
    }

    /// <summary>
    /// El apagado llega con el primer correo del aviso ya ingerido y sin guardar. Si eso se guardara al devolver el evento, al
    /// retomarlo el correo ya constaría, y ni su adjunto ni el acuse llegarían nunca.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Un_apagado_a_mitad_de_la_ingesta_no_confirma_nada_y_al_retomarla_sale_un_unico_acuse(bool cortaLaLlamada)
    {
        await SembrarBuzonAsync();
        Graph.AlLeerElSegundo = () =>
        {
            _parada.Cancel();
            if (cortaLaLlamada)
                throw new OperationCanceledException(_parada.Token);
        };

        await EjecutarUnCicloAsync(ServicioDeCorreo);

        _almacen.Subidas.Should().ContainSingle("control: el primer correo se ingirió entero");
        _almacen.Borradas.Should().Equal(_almacen.Subidas, "no lo referencia nada");
        await ComprobarDevueltoAsync();

        Graph.AlLeerElSegundo = null;
        await RetomarElCorreoAsync();
    }

    /// <summary>El apagado corta el guardado: pudo confirmarse o no. Aquí no lo hizo, y el evento vuelve a la cola.</summary>
    [Fact]
    public async Task Un_apagado_durante_el_guardado_conserva_los_archivos_y_devuelve_el_evento_a_la_cola()
    {
        await SembrarBuzonAsync();
        _alGuardarLoIngerido = CortarElPrimerGuardadoAsync;

        await EjecutarUnCicloAsync(ServicioDeCorreo);

        _guardados.Should().Equal([EstadoEventoWebhook.Completado, EstadoEventoWebhook.Pendiente], "control: se corta el guardado final");
        _almacen.Borradas.Should().BeEmpty("no consta que no se guardara");
        await ComprobarDevueltoAsync();

        await RetomarElCorreoAsync();
    }

    /// <summary>
    /// Lo que se estaba guardando era un fallo, que suma un intento. Si se hubiera confirmado, los intentos ya no serían los de
    /// este reclamo; como lo son, el evento vuelve a la cola.
    /// </summary>
    [Fact]
    public async Task Un_apagado_al_guardar_un_fallo_de_la_ingesta_devuelve_el_evento_a_la_cola()
    {
        await SembrarBuzonAsync();
        Graph.FallaElSegundo = true;
        _alGuardarLoIngerido = CortarElPrimerGuardadoAsync;

        await EjecutarUnCicloAsync(ServicioDeCorreo);

        _guardados.Should().Equal([EstadoEventoWebhook.Pendiente, EstadoEventoWebhook.Pendiente], "control: el del fallo y la devolución");
        await ComprobarDevueltoAsync();
    }

    /// <summary>
    /// El guardado final se confirma y el apagado corta la respuesta. El evento quedó Retenido o en espera, que no suman
    /// intentos; otra réplica lo reclama, y su reclamo tiene los mismos que el de este servicio: no se toca.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Un_apagado_con_el_guardado_ya_confirmado_no_quita_el_evento_a_la_replica_que_lo_reclama(bool retenido)
    {
        await SembrarBuzonAsync();
        await using (var siembra = CrearContexto(_tenant))
        {
            await siembra.ConexionesIntegracion.ExecuteUpdateAsync(s => s.SetProperty(c => c.IdentidadVerificadaUtc, (DateTime?)null));
            if (retenido)
                await siembra.EventosWebhook.ExecuteUpdateAsync(s => s.SetProperty(
                    e => e.FechaRecepcionUtc, DateTime.UtcNow - EventoWebhook.TopeEsperaVerificacion - TimeSpan.FromHours(1)));
        }

        EstadoEventoWebhook? confirmado = null;
        EventoWebhook? deOtra = null;
        _alConfirmarLoIngerido = async () =>
        {
            await using (var liberacion = CrearContexto(_tenant))
            {
                var evento = await liberacion.EventosWebhook.SingleAsync();
                confirmado = evento.Estado;
                evento.Liberar();
                await liberacion.SaveChangesAsync();
                await liberacion.EventosWebhook.ExecuteUpdateAsync(s => s.SetProperty(e => e.SiguienteIntentoEnUtc, (DateTime?)null));
            }

            await using (var otra = CrearContexto(new() { TenantId = _tenant }, [new SinBloqueoDeFila(_ => { })], []))
                deOtra = await new EventoWebhookRepository(otra).ReclamarSiguientePendienteAsync(ProveedorIntegracion.Microsoft365);
            _parada.Cancel();
            throw new OperationCanceledException(_parada.Token);
        };

        await EjecutarUnCicloAsync(ServicioDeCorreo);

        confirmado.Should().Be(retenido ? EstadoEventoWebhook.Retenido : EstadoEventoWebhook.Pendiente, "control: se confirmó");
        deOtra.Should().NotBeNull("control: lo reclama otra réplica");
        _guardados.Should().ContainSingle("no se devuelve");
        await using var lectura = CrearContexto(_tenant);
        var suyo = await lectura.EventosWebhook.SingleAsync();
        (suyo.Estado, suyo.Intentos, suyo.IniciadoEnUtc).Should().Be((EstadoEventoWebhook.Procesando, 0, deOtra!.IniciadoEnUtc));
    }

    /// <summary>
    /// El apagado llega mientras sale la respuesta automática del primero de dos mensajes. Ese mensaje ya está guardado, así que
    /// su respuesta se termina y se registra; el otro espera a que se retome el evento.
    /// </summary>
    [Fact]
    public async Task Un_apagado_durante_la_respuesta_automatica_de_WhatsApp_la_registra_y_al_retomarlo_no_sale_otra()
    {
        await SembrarLineaAsync(conRespuestaDeTriaje: true);
        Meta.LlegaOtro = true;
        Meta.AlAceptar = () =>
        {
            _parada.Cancel();
            return Task.CompletedTask;
        };

        await EjecutarUnCicloAsync(ServicioDeWhatsApp);

        await using (var lectura = CrearContexto(_tenant))
        {
            (await IngeridosAsync(lectura)).Should().Equal(UnDocumento.Wamid);
            (await lectura.Mensajes.CountAsync(m => m.Direccion == DireccionMensaje.Saliente)).Should().Be(1, "la respuesta salió");
            (await lectura.EventosWebhook.SingleAsync()).Estado.Should().Be(EstadoEventoWebhook.Pendiente);
        }
        _avisosDeWhatsApp.Should().Be(1, "al retomarlo se salta: solo se puede avisar ahora");

        _parada = new();
        await EjecutarUnCicloAsync(ServicioDeWhatsApp);

        _avisosDeWhatsApp.Should().Be(2);
        Meta.Aceptados.Should().Be(1);
        _almacen.Borradas.Should().BeEmpty("el archivo es de un mensaje guardado");
        await using var retomado = CrearContexto(_tenant);
        (await IngeridosAsync(retomado)).Should().BeEquivalentTo([UnDocumento.Wamid, "wamid-2"]);
        (await retomado.EventosWebhook.SingleAsync()).Estado.Should().Be(EstadoEventoWebhook.Completado);
    }

    [Fact]
    public async Task Si_la_base_de_datos_rechaza_el_guardado_se_borra_lo_subido()
    {
        await SembrarBuzonAsync();
        _alGuardarLoIngerido = () => throw new DbUpdateException("Rechazado.", new PostgresException("Rechazado.", "ERROR", "ERROR", "23505"));

        await EjecutarUnCicloAsync(ServicioDeCorreo);

        _almacen.Subidas.Should().ContainSingle("control");
        _almacen.Borradas.Should().Equal(_almacen.Subidas);
    }

    /// <summary>
    /// Un guardado que se confirmó sin que TALVEG recibiera la respuesta se reintenta solo, y ese reintento choca: el rechazo es
    /// cierto y, aun así, el archivo tiene un adjunto confirmado.
    /// </summary>
    [Fact]
    public async Task Un_archivo_con_un_adjunto_confirmado_no_se_borra_aunque_el_guardado_se_rechace()
    {
        await SembrarBuzonAsync();
        _alGuardarLoIngerido = async () =>
        {
            if (_guardados.Count > 1)
                return;
            await using var confirmado = CrearContexto(_tenant);
            var hilo = await confirmado.Conversaciones.SingleAsync(c => c.Id == _hiloId);
            var mensaje = hilo.AgregarMensaje(DireccionMensaje.Entrante, hilo.Canal, "contacto@ejemplo.es", "Gracias", DateTime.UtcNow);
            mensaje.AgregarAdjunto("informe.pdf", "application/pdf", 1, _almacen.Subidas[0]);
            confirmado.Add(mensaje);
            await confirmado.SaveChangesAsync();
            throw new DbUpdateConcurrencyException("El reintento choca.");
        };

        await EjecutarUnCicloAsync(ServicioDeCorreo);

        _almacen.Subidas.Should().HaveCount(2, "control: el choque se repite");
        _almacen.Borradas.Should().BeEmpty();
    }

    /// <summary>Un evento cuyo guardado falla queda en proceso; el siguiente del mismo Tenant propietario se ingiere en ese ciclo.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Un_guardado_que_falla_no_frena_al_siguiente_evento(bool deWhatsApp)
    {
        if (deWhatsApp)
            await SembrarLineaAsync(conRespuestaDeTriaje: false);
        else
            await SembrarBuzonAsync();
        await SembrarOtroPendienteAsync();
        _alGuardarLoIngerido = () => _guardados.Count == 1 ? throw new DbUpdateException("Resultado incierto.") : Task.CompletedTask;

        await EjecutarUnCicloAsync(deWhatsApp ? ServicioDeWhatsApp : ServicioDeCorreo);

        await using var lectura = CrearContexto(_tenant);
        (await lectura.EventosWebhook.Select(e => e.Estado).ToListAsync())
            .Should().BeEquivalentTo([EstadoEventoWebhook.Procesando, EstadoEventoWebhook.Completado]);
        _automatizaciones.Ejecuciones.Should().Equal([false], "uno falló");
    }

    /// <summary>De dos estancados, uno no se puede guardar al recuperarlo. El otro se recupera y la cola se ingiere.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Un_estancado_que_no_se_puede_recuperar_no_frena_a_los_demas_y_espera_otro_plazo(bool deWhatsApp)
    {
        await SembrarDosEstancadosAsync(deWhatsApp);
        await SembrarOtroPendienteAsync();
        _alGuardarLoIngerido = () => _guardados.Count == 1 ? throw new DbUpdateException("No se puede guardar.") : Task.CompletedTask;

        await EjecutarUnCicloAsync(deWhatsApp ? ServicioDeWhatsApp : ServicioDeCorreo);

        _automatizaciones.Ejecuciones.Should().Equal([false], "uno no se pudo recuperar");
        await using (var lectura = CrearContexto(_tenant))
        {
            var eventos = await lectura.EventosWebhook.ToListAsync();
            eventos.Select(e => (e.Estado, e.Intentos)).Should().BeEquivalentTo(
                [(EstadoEventoWebhook.Procesando, 0), (EstadoEventoWebhook.Pendiente, 1), (EstadoEventoWebhook.Completado, 0)]);
            eventos.Single(e => e.Estado == EstadoEventoWebhook.Procesando).IniciadoEnUtc
                .Should().BeAfter(DateTime.UtcNow.AddMinutes(-10), "antes llevaba una hora");
        }

        _guardados.Clear();
        await EjecutarUnCicloAsync(deWhatsApp ? ServicioDeWhatsApp : ServicioDeCorreo);

        _guardados.Should().BeEmpty("no se reintenta en cada ciclo");
    }

    /// <summary>
    /// Las recuperaciones que no se pueden guardar no gastan intentos: cuando por fin se guarda una, el evento aún tiene los
    /// suyos y se ingiere. Si contaran, la quinta lo descartaría sin haberlo vuelto a ingerir.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Cuatro_recuperaciones_fallidas_y_una_correcta_dejan_el_evento_en_la_cola_y_se_ingiere(bool deWhatsApp)
    {
        if (deWhatsApp)
            await SembrarLineaAsync(conRespuestaDeTriaje: false);
        else
            await SembrarBuzonAsync();
        var fallan = true;
        _alGuardarLoIngerido = () => fallan ? throw new DbUpdateException("No se puede guardar.") : Task.CompletedTask;
        for (var recuperacion = 1; recuperacion <= 5; recuperacion++)
        {
            fallan = recuperacion < 5;
            await DarPorEstancadosAsync();
            await EjecutarUnCicloAsync(deWhatsApp ? ServicioDeWhatsApp : ServicioDeCorreo);
        }

        _guardados.Should().HaveCount(5).And.OnlyContain(e => e == EstadoEventoWebhook.Pendiente, "control: se intenta en los cinco ciclos");
        await using (var lectura = CrearContexto(_tenant))
        {
            var evento = await lectura.EventosWebhook.SingleAsync();
            (evento.Estado, evento.Intentos).Should().Be((EstadoEventoWebhook.Pendiente, 1), "solo cuenta la que se guardó");
            await lectura.EventosWebhook.ExecuteUpdateAsync(s => s.SetProperty(e => e.SiguienteIntentoEnUtc, (DateTime?)null));
        }

        await EjecutarUnCicloAsync(deWhatsApp ? ServicioDeWhatsApp : ServicioDeCorreo);

        await using var ingerido = CrearContexto(_tenant);
        (await ingerido.EventosWebhook.SingleAsync()).Estado.Should().Be(EstadoEventoWebhook.Completado);
        (await IngeridosAsync(ingerido)).Should().BeEquivalentTo(deWhatsApp ? [UnDocumento.Wamid] : new[] { DosCorreos.DelHilo, DosCorreos.ConAcuse });
    }

    /// <summary>
    /// Ni con los intentos casi agotados: mientras no se pueda guardar, ni se descarta (perdería el mensaje, y en correo sin
    /// marcar su hueco) ni se retiene. Cada vez queda un error con su Id y su Tenant propietario, sin el contenido.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Un_estancado_que_nunca_se_puede_recuperar_se_reintenta_sin_tope_y_no_se_descarta_ni_se_retiene(bool deWhatsApp)
    {
        const int Ciclos = 12;
        await SembrarDosEstancadosAsync(deWhatsApp);
        await using (var siembra = CrearContexto(_tenant))
            await siembra.EventosWebhook.ExecuteUpdateAsync(s => s
                .SetProperty(e => e.Intentos, EventoWebhook.MaximoIntentos - 1)
                .SetProperty(e => e.PayloadCrudo, """{"contenido":"reservado"}"""));
        _alGuardarLoIngerido = () => throw new DbUpdateException("No se puede guardar: reservado.");

        for (var ciclo = 0; ciclo < Ciclos; ciclo++)
        {
            await DarPorEstancadosAsync();
            await EjecutarUnCicloAsync(deWhatsApp ? ServicioDeWhatsApp : ServicioDeCorreo);
        }

        _guardados.Should().HaveCount(2 * Ciclos, "los dos se intentan en cada ciclo");
        await using var lectura = CrearContexto(_tenant);
        var eventos = await lectura.EventosWebhook.ToListAsync();
        eventos.Should().HaveCount(2).And.OnlyContain(e => e.Estado == EstadoEventoWebhook.Procesando
            && e.Intentos == EventoWebhook.MaximoIntentos - 1 && e.IniciadoEnUtc > DateTime.UtcNow.AddMinutes(-10) && !e.PayloadRedactado);
        (await lectura.ConexionesIntegracion.SingleAsync()).HuecoPendienteDesdeUtc.Should().BeNull("no se ha perdido");
        _errores.Should().HaveCount(2 * Ciclos).And.OnlyContain(e =>
            e.Contains(_tenant.ToString(), StringComparison.Ordinal) && !e.Contains("reservado", StringComparison.Ordinal));
        foreach (var evento in eventos)
            _errores.Count(e => e.Contains(evento.Id.ToString(), StringComparison.Ordinal)).Should().Be(Ciclos);
    }

    /// <summary>
    /// En dos Tenants propietarios hay más estancados que fallan de los que caben en un ciclo. Aun así los dos ingieren su cola
    /// en ese ciclo, y en el siguiente se intentan los que se quedaron fuera. También si ni aplazarlos se puede: entonces los ya
    /// intentados completan el ciclo detrás de ellos, y van rotando.
    /// </summary>
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Los_estancados_que_fallan_tienen_un_tope_por_ciclo_y_no_frenan_la_cola_de_ningun_Tenant(bool deWhatsApp, bool noSePuedeAplazar)
    {
        const int Tope = EventosWebhookEnProceso.MaximoRecuperacionesPorCiclo;
        if (deWhatsApp)
            await SembrarLineaAsync(conRespuestaDeTriaje: false);
        else
            await SembrarBuzonAsync();
        var conexionDelOtro = await SembrarOtroTenantAsync(deWhatsApp);
        var estancados = await SembrarEstancadosAsync(_tenant, _conexionDelHiloId, Tope + 2);
        var delOtro = await SembrarEstancadosAsync(_otroTenant!.Value, conexionDelOtro, Tope + 1);
        _alGuardarLoIngerido = () => _guardados[^1] == EstadoEventoWebhook.Pendiente
            ? throw new DbUpdateException("No se puede guardar.")
            : Task.CompletedTask;
        _noSePuedeAplazar = noSePuedeAplazar;

        await EjecutarCiclosAsync(deWhatsApp ? ServicioDeWhatsApp : ServicioDeCorreo, TrasElPrimeroAsync, TrasElSegundoAsync, TrasElTerceroAsync);

        async Task TrasElPrimeroAsync()
        {
            RecuperacionesFallidas().Should().Equal([.. estancados.Take(Tope), .. delOtro.Take(Tope)], "los más antiguos de cada uno");
            _errores.Should().HaveCount(2 * Tope * (noSePuedeAplazar ? 2 : 1), "control: también falla el aplazamiento, o no");
            foreach (var (tenant, suyos) in new[] { (_tenant, estancados), (_otroTenant.Value, delOtro) })
            {
                await using var lectura = CrearContexto(tenant);
                (await lectura.EventosWebhook.SingleAsync(e => !suyos.Contains(e.Id))).Estado
                    .Should().Be(EstadoEventoWebhook.Completado, "su cola avanza en el mismo ciclo");
                (await lectura.EventosWebhook.Where(e => suyos.Contains(e.Id)).ToListAsync())
                    .Should().OnlyContain(e => e.Estado == EstadoEventoWebhook.Procesando && e.Intentos == 0);
            }

            _errores.Clear();
        }

        Task TrasElSegundoAsync()
        {
            RecuperacionesFallidas().Should().Equal(
                noSePuedeAplazar
                    ? [.. estancados.Skip(Tope), .. estancados.Take(Tope - 2), .. delOtro.Skip(Tope), .. delOtro.Take(Tope - 1)]
                    : [.. estancados.Skip(Tope), .. delOtro.Skip(Tope)],
                "primero los que quedaron fuera");
            _errores.Clear();
            return Task.CompletedTask;
        }

        Task TrasElTerceroAsync()
        {
            RecuperacionesFallidas().Should().Equal(
                noSePuedeAplazar
                    ? [.. estancados.Skip(Tope - 2), .. estancados.Take(Tope - 4), .. delOtro.Skip(Tope - 1), .. delOtro.Take(Tope - 2)]
                    : Array.Empty<Guid>(),
                "sigue por donde iba, o esperan todos su plazo");
            return Task.CompletedTask;
        }

        IEnumerable<Guid> RecuperacionesFallidas() => _errores
            .Where(e => e.StartsWith("No se pudo recuperar", StringComparison.Ordinal))
            .Select(e => estancados.Concat(delOtro).Single(id => e.Contains(id.ToString(), StringComparison.Ordinal)));
    }

    /// <summary>
    /// Uno que no se pudo aplazar, y desde entonces más estancados nuevos de los que caben en un ciclo: tiene su sitio en el
    /// siguiente, sin esperar a que se acaben los demás.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Un_estancado_que_no_se_pudo_aplazar_tiene_sitio_aunque_los_demas_llenen_el_ciclo(bool deWhatsApp)
    {
        const int Tope = EventosWebhookEnProceso.MaximoRecuperacionesPorCiclo;
        if (deWhatsApp)
            await SembrarLineaAsync(conRespuestaDeTriaje: false);
        else
            await SembrarBuzonAsync();
        var sinAplazar = (await SembrarEstancadosAsync(_tenant, _conexionDelHiloId, 1)).Single();
        List<Guid> otros = [];
        _alGuardarLoIngerido = () => _guardados[^1] == EstadoEventoWebhook.Pendiente
            ? throw new DbUpdateException("No se puede guardar.")
            : Task.CompletedTask;
        _noSePuedeAplazar = true;

        await EjecutarCiclosAsync(deWhatsApp ? ServicioDeWhatsApp : ServicioDeCorreo, TrasElPrimeroAsync, TrasElSegundoAsync);

        async Task TrasElPrimeroAsync()
        {
            _errores.Should().HaveCount(2).And.OnlyContain(
                e => e.Contains(sinAplazar.ToString(), StringComparison.Ordinal), "control: ni se recupera ni se aplaza");
            _errores.Clear();
            _noSePuedeAplazar = false;
            otros = await SembrarEstancadosAsync(_tenant, _conexionDelHiloId, 2 * Tope);
        }

        Task TrasElSegundoAsync()
        {
            _errores.Select(e => otros.Append(sinAplazar).Single(id => e.Contains(id.ToString(), StringComparison.Ordinal)))
                .Should().Equal([.. otros.Take(Tope - 1), sinAplazar]);
            return Task.CompletedTask;
        }
    }

    /// <summary>
    /// Uno que no se pudo aplazar y al ciclo siguiente sí: deja de tener turno propio. Cuando vuelve a darse por estancado va
    /// detrás de los que llevan más tiempo esperando, en vez de quitarles sitio en cada ciclo.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Un_estancado_que_por_fin_se_aplaza_vuelve_a_esperar_su_turno_como_los_demas(bool deWhatsApp)
    {
        const int Tope = EventosWebhookEnProceso.MaximoRecuperacionesPorCiclo;
        if (deWhatsApp)
            await SembrarLineaAsync(conRespuestaDeTriaje: false);
        else
            await SembrarBuzonAsync();
        var aplazado = (await SembrarEstancadosAsync(_tenant, _conexionDelHiloId, 1)).Single();
        List<Guid> otros = [];
        _alGuardarLoIngerido = () => _guardados[^1] == EstadoEventoWebhook.Pendiente
            ? throw new DbUpdateException("No se puede guardar.")
            : Task.CompletedTask;
        _noSePuedeAplazar = true;

        await EjecutarCiclosAsync(deWhatsApp ? ServicioDeWhatsApp : ServicioDeCorreo, TrasElPrimeroAsync, TrasElSegundoAsync, TrasElTerceroAsync);

        Task TrasElPrimeroAsync()
        {
            _errores.Should().HaveCount(2, "control: ni se recupera ni se aplaza");
            _errores.Clear();
            _noSePuedeAplazar = false;
            return Task.CompletedTask;
        }

        async Task TrasElSegundoAsync()
        {
            _errores.Should().ContainSingle("control: tampoco se recupera, pero se aplaza");
            _errores.Clear();
            await using (var siembra = CrearContexto(_tenant))
            {
                var evento = await siembra.EventosWebhook.SingleAsync(e => e.Id == aplazado);
                evento.IniciadoEnUtc.Should().BeAfter(DateTime.UtcNow.AddMinutes(-10), "control: se aplazó");
                siembra.Entry(evento).Property(e => e.IniciadoEnUtc).CurrentValue = DateTime.UtcNow.AddHours(-1);
                await siembra.SaveChangesAsync();
            }

            otros = await SembrarEstancadosAsync(_tenant, _conexionDelHiloId, 2 * Tope);
        }

        Task TrasElTerceroAsync()
        {
            _errores.Select(e => otros.Append(aplazado).Single(id => e.Contains(id.ToString(), StringComparison.Ordinal)))
                .Should().Equal(otros.Take(Tope), "todos llevan más tiempo estancados que él");
            return Task.CompletedTask;
        }
    }

    [Fact]
    public void Los_que_no_se_pueden_aplazar_se_recuerdan_por_Tenant_propietario_y_se_olvidan_al_dejar_de_estar_estancados()
    {
        var (otroTenant, a, b, c) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        var memoria = new EstancadosSinAplazar();
        memoria.MandarAlFinal(_tenant, a);
        memoria.MandarAlFinal(_tenant, b);
        memoria.MandarAlFinal(otroTenant, c);
        memoria.MandarAlFinal(_tenant, a);

        memoria.Del(_tenant).Should().Equal(b, a);
        memoria.Del(otroTenant).Should().Equal(c);

        memoria.ConservarSolo(_tenant, [a, c]);

        memoria.Del(_tenant).Should().Equal(a);
        memoria.Del(otroTenant).Should().Equal([c], "es de otro Tenant propietario");

        memoria.Olvidar(_tenant, c);
        memoria.Olvidar(_tenant, a);

        memoria.Del(_tenant).Should().BeEmpty();
        memoria.Del(otroTenant).Should().Equal([c], "se olvida solo en el Tenant propietario indicado");
    }

    /// <summary>
    /// La devolución falla antes de confirmar y, antes de que se repita, otro proceso aplaza el evento. Consta que no se guardó
    /// nada y el reclamo sigue siendo el mismo: la marca de inicio nueva no impide devolverlo.
    /// </summary>
    [Fact]
    public async Task Una_devolucion_que_falla_antes_de_confirmar_se_repite_aunque_la_aplacen_entre_medias()
    {
        await SembrarBuzonAsync();
        await DarPorEstancadosAsync();
        DateTime? aplazadoEn = null;
        var fallo = new FallaTrasElPrimerGuardado();
        var aplazamiento = new AntesDeLaSegundaTransaccion(async () =>
        {
            await using var otro = CrearContexto(_tenant);
            var id = (await otro.EventosWebhook.AsNoTracking().SingleAsync()).Id;
            await new EventoWebhookRepository(otro).AplazarRecuperacionAsync(id, TimeSpan.FromMinutes(15), DateTime.UtcNow);
            aplazadoEn = (await otro.EventosWebhook.AsNoTracking().SingleAsync()).IniciadoEnUtc;
        });

        await using (var contexto = ContextoQueReintenta(fallo, aplazamiento))
        {
            var id = (await contexto.EventosWebhook.AsNoTracking().SingleAsync()).Id;
            (await new EventoWebhookRepository(contexto).DevolverAPendienteAsync(id, intentosAlReclamar: 0)).Should().NotBeNull();
        }

        fallo.Guardados.Should().Be(2, "control: el primero falla y se repite");
        aplazadoEn.Should().BeAfter(DateTime.UtcNow.AddMinutes(-10), "control: se aplazó; antes llevaba una hora");
        await using var lectura = CrearContexto(_tenant);
        var evento = await lectura.EventosWebhook.SingleAsync();
        (evento.Estado, evento.Intentos, evento.IniciadoEnUtc).Should().Be((EstadoEventoWebhook.Pendiente, 0, null));
    }

    /// <summary>
    /// La devolución se confirma, se pierde la respuesta y otra réplica reclama el evento antes de que se repita. Devolver no
    /// suma intentos, así que los dos reclamos tienen los mismos: el nuevo no se toca. En SQLite, con la estrategia de ejecución
    /// de la prueba; con la de PostgreSQL, en <c>EventoWebhookRepositoryReclamoTests</c>.
    /// </summary>
    [Fact]
    public async Task Una_devolucion_que_se_repite_tras_perder_la_confirmacion_no_quita_el_reclamo_a_otra_replica()
    {
        await SembrarBuzonAsync();
        await DarPorEstancadosAsync();
        EventoWebhook? deOtra = null;
        var confirmacion = new SePierdeLaPrimeraConfirmacion(async () =>
        {
            await using var otra = CrearContexto(new() { TenantId = _tenant }, [new SinBloqueoDeFila(_ => { })], []);
            deOtra = await new EventoWebhookRepository(otra).ReclamarSiguientePendienteAsync(ProveedorIntegracion.Microsoft365);
        });

        await using (var contexto = ContextoQueReintenta(confirmacion))
        {
            var id = (await contexto.EventosWebhook.AsNoTracking().SingleAsync()).Id;
            (await new EventoWebhookRepository(contexto).DevolverAPendienteAsync(id, intentosAlReclamar: 0)).Should().BeNull();
        }

        confirmacion.Confirmadas.Should().Be(2, "control: se repite");
        deOtra.Should().NotBeNull("control: la devolución llegó a confirmarse");
        await using var lectura = CrearContexto(_tenant);
        var evento = await lectura.EventosWebhook.SingleAsync();
        (evento.Estado, evento.Intentos, evento.IniciadoEnUtc).Should().Be((EstadoEventoWebhook.Procesando, 0, deOtra!.IniciadoEnUtc));
    }

    /// <summary>
    /// Falla la propia confirmación y no se guarda nada. La fila sigue como se leyó, así que se devuelve al repetirla; darlo por
    /// estancado gastaría su último intento y lo descartaría. Si alguien la ha escrito, no consta de quién es el reclamo y no se
    /// toca.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Una_devolucion_que_no_llega_a_confirmarse_se_repite_si_nadie_ha_tocado_el_evento(bool laAplazan)
    {
        const int Intentos = EventoWebhook.MaximoIntentos - 1;
        await SembrarBuzonAsync();
        await DarPorEstancadosAsync();
        await using (var siembra = CrearContexto(_tenant))
            await siembra.EventosWebhook.ExecuteUpdateAsync(s => s.SetProperty(e => e.Intentos, Intentos));
        var fallo = new FallaLaPrimeraConfirmacion();
        var entreMedias = new AntesDeLaSegundaTransaccion(async () =>
        {
            if (!laAplazan)
                return;
            await using var otro = CrearContexto(_tenant);
            var id = (await otro.EventosWebhook.AsNoTracking().SingleAsync()).Id;
            await new EventoWebhookRepository(otro).AplazarRecuperacionAsync(id, TimeSpan.FromMinutes(15), DateTime.UtcNow);
        });

        await using (var contexto = ContextoQueReintenta(fallo, entreMedias))
        {
            var id = (await contexto.EventosWebhook.AsNoTracking().SingleAsync()).Id;
            var devuelto = await new EventoWebhookRepository(contexto).DevolverAPendienteAsync(id, Intentos);
            (devuelto is null).Should().Be(laAplazan);
        }

        fallo.Confirmaciones.Should().Be(2, "control: la primera falla y se repite");
        await using var lectura = CrearContexto(_tenant);
        var evento = await lectura.EventosWebhook.SingleAsync();
        (evento.Estado, evento.Intentos).Should().Be((laAplazan ? EstadoEventoWebhook.Procesando : EstadoEventoWebhook.Pendiente, Intentos));
    }

    /// <summary>Renovar cambia la marca de inicio: al repetirse encuentra la que ella misma guardó, y el reclamo sigue siendo suyo.</summary>
    [Fact]
    public async Task Una_renovacion_que_se_repite_tras_perder_la_confirmacion_conserva_su_reclamo()
    {
        await SembrarBuzonAsync();
        await DarPorEstancadosAsync();
        var confirmacion = new SePierdeLaPrimeraConfirmacion(() => Task.CompletedTask);

        await using (var contexto = ContextoQueReintenta(confirmacion))
        {
            var id = (await contexto.EventosWebhook.AsNoTracking().SingleAsync()).Id;
            (await new EventoWebhookRepository(contexto).RenovarReclamoAsync(id, intentosAlReclamar: 0)).Should().NotBeNull();
        }

        confirmacion.Confirmadas.Should().Be(2, "control: se repite");
        await using var lectura = CrearContexto(_tenant);
        var evento = await lectura.EventosWebhook.SingleAsync();
        (evento.Estado, evento.Intentos).Should().Be((EstadoEventoWebhook.Procesando, 0));
        evento.IniciadoEnUtc.Should().BeAfter(DateTime.UtcNow.AddMinutes(-10), "antes llevaba una hora");
    }

    /// <summary>
    /// El reclamo se confirma y se pierde la respuesta. Lo recibe quien lo hizo, y puede ingerirlo; darlo por estancado gastaría
    /// su último intento y lo descartaría sin haberlo ingerido. Entre medias, otra réplica no lo ve: reclama el siguiente. Al
    /// repetirlo su plazo ya ha vencido, así que sale con uno nuevo.
    /// </summary>
    [Fact]
    public async Task Un_reclamo_que_se_repite_tras_perder_la_confirmacion_entrega_el_mismo_evento()
    {
        const int Intentos = EventoWebhook.MaximoIntentos - 1;
        await SembrarBuzonAsync();
        var siguiente = new EventoWebhook(_conexionDelHiloId, "{}");
        Guid id;
        await using (var siembra = CrearContexto(_tenant))
        {
            id = (await siembra.EventosWebhook.AsNoTracking().SingleAsync()).Id;
            await siembra.EventosWebhook.ExecuteUpdateAsync(s => s
                .SetProperty(e => e.Intentos, Intentos).SetProperty(e => e.FechaRecepcionUtc, DateTime.UtcNow.AddMinutes(-1)));
            siembra.Add(siguiente);
            await siembra.SaveChangesAsync();
        }

        EventoWebhook? deOtra = null;
        var confirmacion = new SePierdeLaPrimeraConfirmacion(async () =>
        {
            await using (var confirmado = CrearContexto(_tenant))
                (await confirmado.EventosWebhook.SingleAsync(e => e.Id == id)).IniciadoEnUtc
                    .Should().BeBefore(DateTime.UtcNow.AddMinutes(-15), "control: su plazo ha vencido");
            await using var otra = CrearContexto(new() { TenantId = _tenant }, [new SinBloqueoDeFila(_ => { })], []);
            deOtra = await new EventoWebhookRepository(otra).ReclamarSiguientePendienteAsync(ProveedorIntegracion.Microsoft365);
        });

        await using (var contexto = ContextoQueReintenta(new ElPrimerGuardadoEsDeHaceUnaHora(), new AuditoriaInterceptor(new ActorFijo()), confirmacion))
        {
            var evento = await new EventoWebhookRepository(contexto).ReclamarSiguientePendienteAsync(ProveedorIntegracion.Microsoft365);

            evento!.Id.Should().Be(id);
            (evento.Estado, evento.Intentos).Should().Be((EstadoEventoWebhook.Procesando, Intentos));
            deOtra!.Id.Should().Be(siguiente.Id);
            confirmacion.Confirmadas.Should().Be(2, "control: se repite");
            evento.IniciadoEnUtc.Should().BeAfter(DateTime.UtcNow.AddMinutes(-10));
            await using (var reclamado = CrearContexto(_tenant))
            {
                (await reclamado.EventosWebhook.SingleAsync(e => e.Id == id)).IniciadoEnUtc.Should().Be(evento.IniciadoEnUtc);
                (await reclamado.RegistrosAuditoria.CountAsync(r => r.EntidadId == id)).Should().Be(2, "el reclamo y su renovación");
            }

            evento.MarcarProcesado();
            await contexto.SaveChangesAsync();
        }

        await using var lectura = CrearContexto(_tenant);
        var guardado = await lectura.EventosWebhook.SingleAsync(e => e.Id == id);
        (guardado.Estado, guardado.Intentos).Should().Be((EstadoEventoWebhook.Completado, Intentos));
    }

    /// <summary>
    /// Al repetir el reclamo se renueva, y tampoco consta esa confirmación. Llegara o no a guardarse, el evento sigue siendo de
    /// quien lo reclamó: lo recibe una vez o, si el apagado impide repetirlo otra vez, vuelve a la cola.
    /// </summary>
    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public async Task Un_reclamo_cuya_renovacion_tambien_pierde_la_confirmacion_no_se_pierde_ni_gasta_un_intento(bool seGuarda, bool apagado)
    {
        const int Intentos = EventoWebhook.MaximoIntentos - 1;
        await SembrarBuzonAsync();
        await using (var siembra = CrearContexto(_tenant))
            await siembra.EventosWebhook.ExecuteUpdateAsync(s => s.SetProperty(e => e.Intentos, Intentos));
        Exception alRenovar = apagado ? new OperationCanceledException() : new TimeoutException("Se perdió la confirmación de la renovación.");
        var confirmacion = new SePierdenElReclamoYSuRenovacion(seGuarda, alRenovar);

        EventoWebhook? evento = null;
        await using (var contexto = ContextoQueReintenta(
                         new ElPrimerGuardadoEsDeHaceUnaHora(), new AuditoriaInterceptor(new ActorFijo()), confirmacion))
        {
            var reclamar = () => new EventoWebhookRepository(contexto).ReclamarSiguientePendienteAsync(ProveedorIntegracion.Microsoft365);
            if (apagado)
                (await reclamar.Should().ThrowAsync<OperationCanceledException>()).Which.Should().BeSameAs(alRenovar);
            else
                evento = await reclamar();
        }

        confirmacion.Confirmaciones.Should().Be(3, "control: el reclamo, su renovación y repetirla o devolverlo");
        await using (var lectura = CrearContexto(_tenant))
        {
            var guardado = await lectura.EventosWebhook.SingleAsync();
            guardado.Intentos.Should().Be(Intentos);
            guardado.Estado.Should().Be(apagado ? EstadoEventoWebhook.Pendiente : EstadoEventoWebhook.Procesando);
            guardado.IniciadoEnUtc.Should().Be(evento?.IniciadoEnUtc);
            (await lectura.RegistrosAuditoria.CountAsync(r => r.EntidadId == guardado.Id)).Should().Be(seGuarda ? 3 : 2, "control: se guarda o no");
            if (!apagado)
            {
                (evento!.Id, evento.Intentos).Should().Be((guardado.Id, Intentos));
                evento.IniciadoEnUtc.Should().BeAfter(DateTime.UtcNow.AddMinutes(-10));
            }
        }

        await using var otra = ContextoQueReintenta();
        var deOtra = await new EventoWebhookRepository(otra).ReclamarSiguientePendienteAsync(ProveedorIntegracion.Microsoft365);
        (deOtra is not null).Should().Be(apagado, "se entrega una sola vez");
    }

    /// <summary>
    /// Sin respuesta del reclamo, otra réplica lo da por estancado y lo reclama. Ya es suyo: ni se entrega dos veces al repetir el
    /// reclamo ni, si el apagado impide repetirlo, se devuelve a la cola mientras ella lo ingiere.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Un_reclamo_sin_confirmacion_no_quita_el_evento_a_la_replica_que_lo_reclama_despues(bool apagado)
    {
        await SembrarBuzonAsync();
        EventoWebhook? deOtra = null;
        var confirmacion = new SePierdenConfirmaciones(1, async () =>
        {
            await using var otra = CrearContexto(_tenant);
            deOtra = await otra.EventosWebhook.SingleAsync();
            deOtra.Estado.Should().Be(EstadoEventoWebhook.Procesando, "control: el primer reclamo se confirmó");
            deOtra.RecuperarSiEstancado(TimeSpan.Zero, DateTime.UtcNow);
            deOtra.MarcarEnProceso();
            await otra.SaveChangesAsync();
            return apagado ? new OperationCanceledException() : new TimeoutException("Se perdió la confirmación.");
        });

        await using (var contexto = ContextoQueReintenta(confirmacion))
        {
            var reclamar = () => new EventoWebhookRepository(contexto).ReclamarSiguientePendienteAsync(ProveedorIntegracion.Microsoft365);
            if (apagado)
                await reclamar.Should().ThrowAsync<OperationCanceledException>();
            else
                (await reclamar()).Should().BeNull();
        }

        confirmacion.Confirmadas.Should().Be(2, "control: se vuelve a mirar");
        await using var lectura = CrearContexto(_tenant);
        var evento = await lectura.EventosWebhook.SingleAsync();
        (evento.Estado, evento.Intentos, evento.IniciadoEnUtc).Should().Be((EstadoEventoWebhook.Procesando, 1, deOtra!.IniciadoEnUtc));
    }

    /// <summary>
    /// El reclamo falla con el evento ya escrito y la transacción se deshace. Al repetirlo se lee la base, no lo que dejó el
    /// primer intento: el evento sale de Pendiente de verdad y queda una sola auditoría.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Un_reclamo_que_falla_antes_de_confirmarse_se_repite_desde_cero(bool alConfirmar)
    {
        await SembrarBuzonAsync();
        var alGuardar = new FallaTrasElPrimerGuardado();
        var confirmacion = new FallaLaPrimeraConfirmacion();

        Guid id;
        await using (var contexto = ContextoQueReintenta(
                         new AuditoriaInterceptor(new ActorFijo()), alConfirmar ? confirmacion : alGuardar))
        {
            var evento = await new EventoWebhookRepository(contexto).ReclamarSiguientePendienteAsync(ProveedorIntegracion.Microsoft365);
            id = evento!.Id;
            contexto.ChangeTracker.HasChanges().Should().BeFalse();
        }

        (alConfirmar ? confirmacion.Confirmaciones : alGuardar.Guardados).Should().Be(2, "control: el primero falla y se repite");
        await using var lectura = CrearContexto(_tenant);
        var guardado = await lectura.EventosWebhook.SingleAsync();
        (guardado.Estado, guardado.Intentos).Should().Be((EstadoEventoWebhook.Procesando, 0));
        (await lectura.RegistrosAuditoria.CountAsync(r => r.EntidadId == id)).Should().Be(1);
    }

    /// <summary>
    /// El reclamo se confirma, pero no hay forma de entregarlo: se agotan los reintentos o el apagado corta la confirmación.
    /// Vuelve a la cola con los mismos intentos, también si a la devolución se le pierde la respuesta, se repita después o no, y
    /// sale el fallo original y no el de la devolución.
    /// </summary>
    /// <param name="perdidas">Las confirmaciones de la devolución que se pierden.</param>
    /// <param name="transitorias">Si esas pérdidas se reintentan.</param>
    /// <param name="devoluciones">Las veces que se confirma la devolución.</param>
    [Theory]
    [InlineData(false, 0, false, 1)]
    [InlineData(false, 1, true, 2)]
    [InlineData(true, 0, false, 1)]
    [InlineData(true, 1, false, 1)]
    [InlineData(true, 1, true, 2)]
    [InlineData(true, 3, true, 3)]
    public async Task Un_reclamo_confirmado_que_no_se_puede_entregar_vuelve_a_la_cola_sin_gastar_un_intento(
        bool apagado, int perdidas, bool transitorias, int devoluciones)
    {
        var delReclamo = apagado ? 1 : 3;
        const int Intentos = EventoWebhook.MaximoIntentos - 1;
        await SembrarBuzonAsync();
        await using (var siembra = CrearContexto(_tenant))
            await siembra.EventosWebhook.ExecuteUpdateAsync(s => s.SetProperty(e => e.Intentos, Intentos));
        var fallos = new List<Exception>();
        var confirmacion = new SePierdenConfirmaciones(delReclamo + perdidas, () =>
        {
            var seReintenta = fallos.Count < delReclamo ? !apagado : transitorias;
            fallos.Add(seReintenta ? new TimeoutException("Se perdió la confirmación.") : new OperationCanceledException());
            return Task.FromResult(fallos[^1]);
        });

        await using (var contexto = ContextoQueReintenta(confirmacion))
        {
            var reclamar = () => new EventoWebhookRepository(contexto).ReclamarSiguientePendienteAsync(ProveedorIntegracion.Microsoft365);
            var original = apagado
                ? (await reclamar.Should().ThrowAsync<OperationCanceledException>()).Which
                : (await reclamar.Should().ThrowAsync<RetryLimitExceededException>()).Which.InnerException;
            original.Should().BeSameAs(fallos[delReclamo - 1], "el último del reclamo, no el de la devolución");
        }

        fallos.Should().HaveCount(delReclamo + perdidas, "control");
        confirmacion.Confirmadas.Should().Be(delReclamo + devoluciones, "control: los intentos del reclamo y los de la devolución");
        await using (var lectura = CrearContexto(_tenant))
        {
            var evento = await lectura.EventosWebhook.SingleAsync();
            (evento.Estado, evento.Intentos, evento.IniciadoEnUtc).Should().Be((EstadoEventoWebhook.Pendiente, Intentos, null));
        }

        await using var otra = ContextoQueReintenta();
        (await new EventoWebhookRepository(otra).ReclamarSiguientePendienteAsync(ProveedorIntegracion.Microsoft365)).Should().NotBeNull();
    }

    [Fact]
    public async Task Un_reclamo_no_descarta_cambios_ajenos_sin_guardar()
    {
        await SembrarBuzonAsync();
        await using var contexto = ContextoQueReintenta();
        contexto.Add(new EventoWebhook(_conexionDelHiloId, "{}"));

        var reclamar = () => new EventoWebhookRepository(contexto).ReclamarSiguientePendienteAsync(ProveedorIntegracion.Microsoft365);

        await reclamar.Should().ThrowAsync<InvalidOperationException>();
        contexto.ChangeTracker.HasChanges().Should().BeTrue("lo ajeno sigue pendiente");
    }

    /// <summary>
    /// Con el apagado ya pedido se corta una conexión y lo que sale no es una cancelación. La ingesta lo anota como un fallo del
    /// evento o, si ni eso puede, deja salir la excepción: en los dos casos vuelve a la cola sin gastar un intento. En correo no
    /// se guardó nada y se borra lo subido; en WhatsApp pudo haber un guardado previo y se conserva.
    /// </summary>
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Un_fallo_que_no_es_una_cancelacion_durante_el_apagado_devuelve_el_evento_a_la_cola(bool deWhatsApp, bool saleDeLaIngesta)
    {
        if (deWhatsApp)
            await SembrarLineaAsync(conRespuestaDeTriaje: false);
        else
            await SembrarBuzonAsync();
        Meta.LlegaOtroDocumento = true;
        _noSePuedeAnotarElFallo = saleDeLaIngesta;
        Graph.AlLeerElSegundo = Meta.AlDescargarElSegundo = () =>
        {
            _parada.Cancel();
            throw new InvalidOperationException("Se cortó la conexión.");
        };

        await EjecutarUnCicloAsync(deWhatsApp ? ServicioDeWhatsApp : ServicioDeCorreo);

        _guardados.Should().Equal([EstadoEventoWebhook.Pendiente], "solo se guarda la devolución");
        _errores.Should().HaveCount(saleDeLaIngesta ? 1 : 0, "control: la excepción sale de la ingesta o no");
        _almacen.Subidas.Should().ContainSingle("control: el primero se ingirió entero");
        _almacen.Borradas.Should().Equal(deWhatsApp ? [] : _almacen.Subidas);
        await ComprobarDevueltoAsync();

        Graph.AlLeerElSegundo = Meta.AlDescargarElSegundo = null;
        _noSePuedeAnotarElFallo = false;
        _parada = new();
        await EjecutarUnCicloAsync(deWhatsApp ? ServicioDeWhatsApp : ServicioDeCorreo);

        await using var retomado = CrearContexto(_tenant);
        (await retomado.EventosWebhook.SingleAsync()).Estado.Should().Be(EstadoEventoWebhook.Completado);
        (await IngeridosAsync(retomado)).Should().HaveCount(2);
    }

    /// <summary>Como en correo: el apagado corta el guardado final, que pudo confirmarse o no. Aquí no lo hizo.</summary>
    [Fact]
    public async Task Un_apagado_durante_el_guardado_final_de_WhatsApp_conserva_los_archivos_y_devuelve_el_evento_a_la_cola()
    {
        await SembrarLineaAsync(conRespuestaDeTriaje: false);
        _alGuardarLoIngerido = CortarElPrimerGuardadoAsync;

        await EjecutarUnCicloAsync(ServicioDeWhatsApp);

        _guardados.Should().Equal([EstadoEventoWebhook.Completado, EstadoEventoWebhook.Pendiente], "control: se corta el guardado final");
        _almacen.Subidas.Should().ContainSingle("control");
        _almacen.Borradas.Should().BeEmpty("no consta que no se guardara");
        _avisosDeWhatsApp.Should().Be(0);
        await ComprobarDevueltoAsync();

        _parada = new();
        await EjecutarUnCicloAsync(ServicioDeWhatsApp);

        _avisosDeWhatsApp.Should().Be(1);
        await using var retomado = CrearContexto(_tenant);
        (await IngeridosAsync(retomado)).Should().Equal(UnDocumento.Wamid);
        (await retomado.EventosWebhook.SingleAsync()).Estado.Should().Be(EstadoEventoWebhook.Completado);
        (await retomado.AdjuntosMensaje.SingleAsync()).ArchivoUrl.Should().Be(_almacen.Subidas[1]);
    }

    [Fact]
    public async Task Un_mensaje_de_WhatsApp_que_choca_se_repite_enseguida_y_se_avisa_una_vez()
    {
        await SembrarLineaAsync(conRespuestaDeTriaje: false);
        _alGuardarLoIngerido = () => _guardados.Count == 1 ? CambiarElHiloAsync() : Task.CompletedTask;

        await EjecutarUnCicloAsync(ServicioDeWhatsApp);

        _guardados.Should().HaveCount(2, "control: el primer guardado choca");
        await using var lectura = CrearContexto(_tenant);
        (await IngeridosAsync(lectura)).Should().Equal(UnDocumento.Wamid);
        (await lectura.EventosWebhook.SingleAsync()).Estado.Should().Be(EstadoEventoWebhook.Completado);
        _almacen.Borradas.Should().Equal([_almacen.Subidas[0]], "lo subido en la ingesta que no se guardó");
        (await lectura.AdjuntosMensaje.SingleAsync()).ArchivoUrl.Should().Be(_almacen.Subidas[1]);
        _avisosDeWhatsApp.Should().Be(1);
        Meta.Aceptados.Should().Be(0);
        _automatizaciones.Ejecuciones.Should().Equal(true);
    }

    /// <summary>
    /// Dos mensajes del mismo teléfono: el primero abre la conversación y recibe la respuesta automática, y el choque llega al
    /// guardar el segundo. Repetir la ingesta ya no es repetir un guardado deshecho.
    /// </summary>
    [Fact]
    public async Task Si_ya_salio_la_respuesta_automatica_de_WhatsApp_el_choque_no_se_repite()
    {
        await SembrarLineaAsync(conRespuestaDeTriaje: true);
        Meta.LlegaOtro = true;
        _alGuardarLoIngerido = async () =>
        {
            Meta.Aceptados.Should().Be(1, "control: el cambio ajeno llega después de la respuesta automática");
            await using (var otro = CrearContexto(_tenant))
                _hiloId = (await otro.Conversaciones.SingleAsync(c => c.TelefonoContacto == Telefono)).Id;
            await CambiarElHiloAsync();
        };

        await EjecutarUnCicloAsync(ServicioDeWhatsApp);

        Meta.Aceptados.Should().Be(1);
        Meta.Recibidos.Should().Be(1, "no se repite");
        _guardados.Should().Equal([EstadoEventoWebhook.Completado], "control: la ingesta se completó, así que solo la frena la respuesta automática");
        _automatizaciones.Ejecuciones.Should().Equal([false], "control: el guardado final choca");
        await using var lectura = CrearContexto(_tenant);
        var evento = await lectura.EventosWebhook.SingleAsync();
        evento.Estado.Should().Be(EstadoEventoWebhook.Procesando, "lo recupera el camino de siempre");
        evento.Intentos.Should().Be(0);
        (await IngeridosAsync(lectura)).Should().Equal([UnDocumento.Wamid], "se guardó antes de responder; el otro espera a que se recupere el evento");
        (await lectura.Mensajes.CountAsync(m => m.Direccion == DireccionMensaje.Saliente)).Should().Be(1, "control: la respuesta automática quedó registrada");
        _almacen.Borradas.Should().BeEmpty("el archivo es de un mensaje guardado");
    }

    private Task CortarElPrimerGuardadoAsync()
    {
        if (_guardados.Count > 1)
            return Task.CompletedTask;
        _parada.Cancel();
        throw new OperationCanceledException(_parada.Token);
    }

    private async Task ComprobarDevueltoAsync()
    {
        Graph.Respondidos.Should().BeEmpty();
        await using var lectura = CrearContexto(_tenant);
        (await IngeridosAsync(lectura)).Should().BeEmpty("nada de lo ingerido a medias se guarda");
        (await lectura.AdjuntosMensaje.CountAsync()).Should().Be(0);
        var evento = await lectura.EventosWebhook.SingleAsync();
        evento.Estado.Should().Be(EstadoEventoWebhook.Pendiente);
        evento.Intentos.Should().Be(0, "un apagado no gasta un intento");
    }

    private async Task RetomarElCorreoAsync()
    {
        _parada = new();
        await EjecutarUnCicloAsync(ServicioDeCorreo);

        Graph.Respondidos.Should().Equal([DosCorreos.ConAcuse], "un solo acuse");
        await using var lectura = CrearContexto(_tenant);
        (await IngeridosAsync(lectura)).Should().BeEquivalentTo([DosCorreos.DelHilo, DosCorreos.ConAcuse]);
        (await lectura.AdjuntosMensaje.SingleAsync()).ArchivoUrl.Should().Be(_almacen.Subidas[1]);
        (await lectura.EventosWebhook.SingleAsync()).Estado.Should().Be(EstadoEventoWebhook.Completado);
    }

    private static Task<List<string?>> IngeridosAsync(CaeManagerDbContext contexto) => contexto.Mensajes
        .Where(m => m.Direccion == DireccionMensaje.Entrante && m.MensajeExternoId != null).Select(m => m.MensajeExternoId).ToListAsync();

    private async Task CambiarElHiloAsync()
    {
        await using var otro = CrearContexto(_tenant);
        (await otro.Conversaciones.SingleAsync(c => c.Id == _hiloId)).Asignar(Guid.NewGuid());
        await otro.SaveChangesAsync();
    }

    private async Task SembrarBuzonAsync()
    {
        await using var siembra = CrearContexto(_tenant);
        await AcusesDelLoteTrasUnChoqueTests.CrearTablaDeReservasAsync(siembra);
        await ImitarXminAsync(siembra);
        var buzon = new ConexionIntegracion("cae@ejemplo.es", "Buzón CAE");
        buzon.FijarIdentidadBuzon("identidad-cae");
        buzon.MarcarIdentidadVerificada(DateTime.UtcNow);
        buzon.FijarAcuseAutomatico(true);
        var hilo = new Conversacion("Documentación");
        hilo.AsociarConexion(buzon.Id, "hilo-1");
        (_hiloId, _conexionDelHiloId) = (hilo.Id, buzon.Id);
        siembra.AddRange(buzon, new CredencialIntegracion(buzon.Id, "refresco-inicial"), hilo, new EventoWebhook(_conexionDelHiloId, "{}"));
        await siembra.SaveChangesAsync();
    }

    /// <summary>Con respuesta de triaje, el teléfono es nuevo; sin ella, ya tiene una conversación abierta.</summary>
    private async Task SembrarLineaAsync(bool conRespuestaDeTriaje)
    {
        await using var siembra = CrearContexto(_tenant);
        await ImitarXminAsync(siembra);
        var conexion = new ConexionIntegracion("+34600000001", "Línea", proveedor: ProveedorIntegracion.WhatsApp);
        _conexionDelHiloId = conexion.Id;
        siembra.AddRange(conexion, new EventoWebhook(conexion.Id, "{}"), new LineaWhatsApp(
            conexion.Id, "111222333", "waba-1", "+34600000001", "token", ModoAsignacionLinea.GestorFijo, Guid.NewGuid(),
            conRespuestaDeTriaje ? "¿De qué empresa nos escribes?" : null));
        if (!conRespuestaDeTriaje)
        {
            var hilo = Conversacion.CrearWhatsApp(Telefono, conexion.Id, null, null);
            _hiloId = hilo.Id;
            siembra.Add(hilo);
        }

        await siembra.SaveChangesAsync();
    }

    /// <summary>
    /// Un valor nuevo con cada escritura del evento. Es aleatorio para que, como el de verdad, no dependa del reloj ni se repita
    /// si la transacción que lo escribió se deshace.
    /// </summary>
    private static Task ImitarXminAsync(CaeManagerDbContext contexto) => contexto.Database.ExecuteSqlRawAsync("""
        CREATE UNIQUE INDEX "UX_ProcesamientosEventoBandejaSalida_EventoSuscriptor"
            ON "ProcesamientosEventoBandejaSalida" ("TenantId", "EventoId", "Suscriptor");
        CREATE UNIQUE INDEX "UX_EventosBandejaSalida_Clave"
            ON "EventosBandejaSalida" ("TenantId", "Tipo", "ClaveIdempotencia");
        ALTER TABLE "EventosWebhook" ADD COLUMN "XminImitado" TEXT NOT NULL DEFAULT '';
        CREATE TRIGGER "CambiaElXminImitado" AFTER UPDATE ON "EventosWebhook" WHEN NEW."XminImitado" = OLD."XminImitado"
        BEGIN
            UPDATE "EventosWebhook" SET "XminImitado" = hex(randomblob(16)) WHERE rowid = NEW.rowid;
        END;
        """);

    private async Task SembrarOtroPendienteAsync()
    {
        await using var siembra = CrearContexto(_tenant);
        siembra.Add(new EventoWebhook(_conexionDelHiloId, "{}"));
        await siembra.SaveChangesAsync();
    }

    /// <summary>Dos eventos reclamados hace una hora. Devuelve el Id de uno.</summary>
    private async Task<Guid> SembrarDosEstancadosAsync(bool deWhatsApp)
    {
        if (deWhatsApp)
            await SembrarLineaAsync(conRespuestaDeTriaje: false);
        else
            await SembrarBuzonAsync();
        await using var siembra = CrearContexto(_tenant);
        var otro = new EventoWebhook(_conexionDelHiloId, "{}");
        siembra.Add(otro);
        await siembra.SaveChangesAsync();
        await DarPorEstancadosAsync();
        return otro.Id;
    }

    /// <summary>Otro Tenant propietario, con su conexión y un evento pendiente. Devuelve el Id de la conexión.</summary>
    private async Task<Guid> SembrarOtroTenantAsync(bool deWhatsApp)
    {
        _otroTenant = Guid.NewGuid();
        await using var siembra = CrearContexto(_otroTenant.Value);
        var conexion = deWhatsApp
            ? new ConexionIntegracion("+34600000002", "Otra línea", proveedor: ProveedorIntegracion.WhatsApp)
            : new ConexionIntegracion("otro@ejemplo.es", "Otro buzón");
        if (deWhatsApp)
        {
            siembra.Add(new LineaWhatsApp(
                conexion.Id, "444555666", "waba-2", "+34600000002", "token", ModoAsignacionLinea.GestorFijo, Guid.NewGuid(), null));
        }
        else
        {
            conexion.FijarIdentidadBuzon("identidad-otro");
            conexion.MarcarIdentidadVerificada(DateTime.UtcNow);
            siembra.Add(new CredencialIntegracion(conexion.Id, "refresco-inicial"));
        }

        siembra.AddRange(conexion, new EventoWebhook(conexion.Id, "{}"));
        await siembra.SaveChangesAsync();
        return conexion.Id;
    }

    /// <summary>Eventos reclamados hace más de una hora, cada uno un minuto después que el anterior. Devuelve sus Ids en ese orden.</summary>
    private async Task<List<Guid>> SembrarEstancadosAsync(Guid tenant, Guid conexionId, int cuantos)
    {
        await using var siembra = CrearContexto(tenant);
        var primero = DateTime.UtcNow.AddHours(-2);
        var ids = new List<Guid>();
        for (var i = 0; i < cuantos; i++)
        {
            var evento = new EventoWebhook(conexionId, "{}");
            evento.MarcarEnProceso();
            siembra.Add(evento).Property(e => e.IniciadoEnUtc).CurrentValue = primero.AddMinutes(i);
            ids.Add(evento.Id);
        }

        await siembra.SaveChangesAsync();
        return ids;
    }

    /// <summary>Con una estrategia de ejecución que reintenta, como la de PostgreSQL en producción.</summary>
    private CaeManagerDbContext ContextoQueReintenta(params IInterceptor[] interceptores) => CrearContexto(
        new() { TenantId = _tenant }, [.. interceptores, new SinBloqueoDeFila(_ => { })], [], dependencias => new ReintentaSiCaduca(dependencias));

    /// <summary>Todos los eventos, reclamados hace una hora.</summary>
    private async Task DarPorEstancadosAsync()
    {
        await using var contexto = CrearContexto(_tenant);
        await contexto.EventosWebhook.ExecuteUpdateAsync(s => s
            .SetProperty(e => e.Estado, EstadoEventoWebhook.Procesando)
            .SetProperty(e => e.IniciadoEnUtc, DateTime.UtcNow.AddHours(-1)));
    }

    private BackgroundService ServicioDeCorreo(IServiceScopeFactory ambitos, IEleccionLiderService lider) =>
        new IngestaWebhookHostedService(ambitos, lider, TimeProvider.System, new Registro<IngestaWebhookHostedService>(AnotarError));

    private BackgroundService ServicioDeWhatsApp(IServiceScopeFactory ambitos, IEleccionLiderService lider) =>
        new IngestaWebhookWhatsAppHostedService(
            ambitos, lider, new SenalIngestaWhatsApp(), TimeProvider.System, new Registro<IngestaWebhookWhatsAppHostedService>(AnotarError));

    private void AnotarError(LogLevel nivel, string texto)
    {
        if (nivel == LogLevel.Error)
            _errores.Add(texto);
    }

    /// <summary>El registro de la propia ingesta, que falla si se le pide: es lo primero que hace al anotar un fallo del evento.</summary>
    private void AlRegistrarLaIngesta(LogLevel nivel, string texto)
    {
        _trazasDeLaIngesta.Add(texto);
        if (_noSePuedeAnotarElFallo)
            throw new InvalidOperationException("No se puede anotar el fallo.");
    }

    private Task EjecutarUnCicloAsync(Func<IServiceScopeFactory, IEleccionLiderService, BackgroundService> crear) =>
        EjecutarCiclosAsync(crear, () => Task.CompletedTask);

    /// <summary>
    /// Tantos ciclos como comprobaciones, cada una tras el suyo, con la misma instancia del servicio: se para y se vuelve a
    /// arrancar entre ellos para no esperar a su sondeo.
    /// </summary>
    private async Task EjecutarCiclosAsync(
        Func<IServiceScopeFactory, IEleccionLiderService, BackgroundService> crear, params Func<Task>[] trasCadaCiclo)
    {
        await using var servicios = Servicios();
        var lider = new LiderDeUnCiclo();
        using var servicio = crear(servicios.GetRequiredService<IServiceScopeFactory>(), lider);
        foreach (var comprobar in trasCadaCiclo)
        {
            lider.EmpezarOtro();
            await servicio.StartAsync(_parada.Token);
            try
            {
                await lider.CicloTerminado.Task.WaitAsync(TimeSpan.FromSeconds(30));
            }
            finally
            {
                await servicio.StopAsync(CancellationToken.None);
            }

            await comprobar();
        }
    }

    /// <summary>Un contexto por ámbito, con el Tenant que fija el servicio: sin él, no vería ni la conexión ni el evento.</summary>
    private ServiceProvider Servicios()
    {
        var tenants = new List<Tenant>();
        foreach (var id in _otroTenant is { } otro ? new[] { _tenant, otro } : [_tenant])
        {
            tenants.Add(new Tenant("Tenant propietario de prueba"));
            typeof(Entity).GetProperty(nameof(Entity.Id))!.SetValue(tenants[^1], id);
        }

        return new ServiceCollection()
            .AddSingleton(SondeoConRetrocesoTests.Doble<ITenantsQueryContext>.Crear(metodo => metodo.Name == $"get_{nameof(ITenantsQueryContext.Tenants)}"
                ? new SondeoConRetrocesoTests.ConsultaAsincrona<Tenant>(tenants.AsQueryable())
                : null))
            .AddSingleton<IRegistroAutomatizacionesService>(_automatizaciones)
            .AddSingleton<IFileStorageService>(_almacen)
            .AddSingleton(SondeoConRetrocesoTests.Doble<IPublisher>.Crear(_ =>
            {
                _avisosDeWhatsApp++;
                return Task.CompletedTask;
            }))
            .AddScoped<ITenantActual>(_ => new TenantActualAmbiental { TenantId = AmbitoTenantExplicito.TenantIdActual })
            .AddScoped(_ => CrearContexto(
                new TenantActualAmbiental { TenantId = AmbitoTenantExplicito.TenantIdActual },
                [new AlGuardarLoIngerido(AlGuardarAsync, () => _alConfirmarLoIngerido()), new SinBloqueoDeFila(_antesDeBloquearElEvento),
                    new AlAplazar(() => _noSePuedeAplazar), new CorteDeLectura(() => _sinLecturaDeSalidas), _corteDeReserva], []))
            .AddScoped<IUnitOfWork>(sp => sp.GetRequiredService<CaeManagerDbContext>())
            .AddScoped<CompensacionBlobsHuerfanosIngesta.ConsultarClavesConfirmadas>(
                sp => sp.GetRequiredService<CaeManagerDbContext>().ObtenerClavesAdjuntosConfirmadosAsync)
            .AddScoped<IEventoWebhookRepository, EventoWebhookRepository>()
            .AddScoped<IConexionIntegracionRepository, ConexionIntegracionRepository>()
            .AddScoped(sp => IngestaEnUnaConversacionCargadaTests.IngestaDeCorreo(
                sp.GetRequiredService<CaeManagerDbContext>(), _graph, _almacen, new Registro<IngestaWebhookService>(AlRegistrarLaIngesta)))
            .AddScoped(sp => IngestaEnUnaConversacionCargadaTests.IngestaDeWhatsApp(
                sp.GetRequiredService<CaeManagerDbContext>(), _meta, _almacen, new Registro<IngestaWebhookWhatsAppService>(AlRegistrarLaIngesta),
                _hayUnCasoCritico ? new ApuntaUnCasoCritico(sp.GetRequiredService<CaeManagerDbContext>(), _tenant) : null,
                _seDeshaceElPrimerGuardado ? new PrimerGuardadoDeshecho(sp.GetRequiredService<CaeManagerDbContext>(), () => _guardadosDeshechos++ == 0)
                    : _perderConfirmacion ? new ConfirmadaSinRespuesta(sp.GetRequiredService<CaeManagerDbContext>(), () => _cortesTrasCommit++)
                    : _noSeSabeSiSeGuardo ? new ResultadoDesconocido(sp.GetRequiredService<CaeManagerDbContext>())
                    : _seRecuperaLaConfirmacion ? new ConfirmacionRecuperada(sp.GetRequiredService<CaeManagerDbContext>())
                    : _cortesDelGuardado > 0 ? new GuardadoRepetido(sp.GetRequiredService<CaeManagerDbContext>(), () => _cortesDelGuardado-- > 0)
                    : null,
                _noSeSabeQuienPuedeAtender ? new AccesoSinRespuesta() : _elAccesoEstaCambiando ? new AccesoCambiando() : null))
            .AddScoped(sp => AcusesDelLoteTrasUnChoqueTests.Servicio(sp.GetRequiredService<CaeManagerDbContext>(), _tenant, _graph))
            .BuildServiceProvider();

        Task AlGuardarAsync(EstadoEventoWebhook estado)
        {
            _guardados.Add(estado);
            return _alGuardarLoIngerido();
        }
    }

    /// <summary>El guardado que saca al evento de Procesando, con el estado en que lo deja, y no los demás del ámbito.</summary>
    private sealed class AlGuardarLoIngerido(Func<EstadoEventoWebhook, Task> aviso, Func<Task> alConfirmar) : SaveChangesInterceptor
    {
        private bool _guardaLoIngerido;

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            var evento = eventData.Context!.ChangeTracker.Entries<EventoWebhook>()
                .SingleOrDefault(e => e.State == EntityState.Modified && e.Entity.Estado != EstadoEventoWebhook.Procesando);
            _guardaLoIngerido = evento is not null;
            if (evento is not null)
                await aviso(evento.Entity.Estado);
            return result;
        }

        public override async ValueTask<int> SavedChangesAsync(
            SaveChangesCompletedEventData eventData, int result, CancellationToken cancellationToken = default)
        {
            if (_guardaLoIngerido)
                await alConfirmar();
            return result;
        }
    }

    /// <summary>
    /// SQLite no tiene FOR UPDATE ni xmin: el primero se quita de las consultas del repositorio, que por lo demás son las reales,
    /// y en lugar del segundo se lee el de <see cref="ImitarXminAsync"/>. Los de verdad se prueban con PostgreSQL, en
    /// <c>EventoWebhookRepositoryReclamoTests</c>. Avisa antes de bloquear un evento concreto.
    /// </summary>
    private sealed class SinBloqueoDeFila(Action<DbCommand> antesDeBloquearElEvento) : DbCommandInterceptor
    {
        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            var sinReclamo = command.CommandText.Replace("FOR UPDATE OF eventos SKIP LOCKED", string.Empty, StringComparison.Ordinal);
            if (sinReclamo.Contains("FOR UPDATE OF eventos", StringComparison.Ordinal))
                antesDeBloquearElEvento(command);
            command.CommandText = sinReclamo
                .Replace("FOR UPDATE OF eventos", string.Empty, StringComparison.Ordinal)
                .Replace("eventos.xmin::text", "eventos.\"XminImitado\"", StringComparison.Ordinal);
            return ValueTask.FromResult(result);
        }
    }

    /// <summary>Aplazar es la única orden del servicio que escribe en la cola sin pasar por un guardado.</summary>
    private sealed class AlAplazar(Func<bool> falla) : DbCommandInterceptor
    {
        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default) =>
            falla() && command.CommandText.StartsWith("UPDATE \"EventosWebhook\"", StringComparison.Ordinal)
                ? throw new InvalidOperationException("No se puede aplazar.")
                : ValueTask.FromResult(result);
    }

    /// <summary>La primera transacción se confirma, pasa algo y su respuesta no llega.</summary>
    private sealed class SePierdeLaPrimeraConfirmacion(Func<Task> alConfirmar) : DbTransactionInterceptor
    {
        public int Confirmadas { get; private set; }

        public override async Task TransactionCommittedAsync(
            DbTransaction transaction, TransactionEndEventData eventData, CancellationToken cancellationToken = default)
        {
            if (++Confirmadas > 1)
                return;
            await alConfirmar();
            throw new TimeoutException("Se perdió la confirmación.");
        }
    }

    /// <summary>Las primeras transacciones se confirman, pasa algo y en lugar de la respuesta llega un fallo.</summary>
    private sealed class SePierdenConfirmaciones(int cuantas, Func<Task<Exception>> alConfirmar) : DbTransactionInterceptor
    {
        public int Confirmadas { get; private set; }

        public override async Task TransactionCommittedAsync(
            DbTransaction transaction, TransactionEndEventData eventData, CancellationToken cancellationToken = default)
        {
            if (++Confirmadas <= cuantas)
                throw await alConfirmar();
        }
    }

    /// <summary>
    /// El reclamo se confirma y se pierde la respuesta. Al repetirlo, su renovación también falla: tras confirmarse o antes de
    /// llegar a la base, y entonces se deshace.
    /// </summary>
    private sealed class SePierdenElReclamoYSuRenovacion(bool seGuardaLaRenovacion, Exception alRenovar) : DbTransactionInterceptor
    {
        public int Confirmaciones { get; private set; }

        public override ValueTask<InterceptionResult> TransactionCommittingAsync(
            DbTransaction transaction, TransactionEventData eventData, InterceptionResult result, CancellationToken cancellationToken = default) =>
            ++Confirmaciones == 2 && !seGuardaLaRenovacion ? throw alRenovar : ValueTask.FromResult(result);

        public override Task TransactionCommittedAsync(
            DbTransaction transaction, TransactionEndEventData eventData, CancellationToken cancellationToken = default)
        {
            if (Confirmaciones == 1)
                throw new TimeoutException("Se perdió la confirmación del reclamo.");
            return Confirmaciones == 2 ? throw alRenovar : Task.CompletedTask;
        }
    }

    /// <summary>El primer reclamo queda guardado con el plazo ya vencido, como si se retomara mucho después de escribirlo.</summary>
    private sealed class ElPrimerGuardadoEsDeHaceUnaHora : SaveChangesInterceptor
    {
        private bool _guardado;

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (!_guardado)
                eventData.Context!.ChangeTracker.Entries<EventoWebhook>().Single().Property(e => e.IniciadoEnUtc).CurrentValue = DateTime.UtcNow.AddHours(-1);
            _guardado = true;
            return ValueTask.FromResult(result);
        }
    }

    private sealed class ActorFijo : IActorAuditoria
    {
        private readonly ActorAuditoria _actor = ActorAuditoria.Normal(Guid.NewGuid());

        public Task<ActorAuditoria> ObtenerAsync() => Task.FromResult(_actor);

        public ActorAuditoria? ObtenerSiYaEstaResuelto() => _actor;
    }

    /// <summary>La primera confirmación falla antes de llegar a la base, y la transacción se deshace.</summary>
    private sealed class FallaLaPrimeraConfirmacion : DbTransactionInterceptor
    {
        public int Confirmaciones { get; private set; }

        public override ValueTask<InterceptionResult> TransactionCommittingAsync(
            DbTransaction transaction, TransactionEventData eventData, InterceptionResult result, CancellationToken cancellationToken = default) =>
            ++Confirmaciones == 1 ? throw new TimeoutException("No se pudo confirmar.") : ValueTask.FromResult(result);
    }

    /// <summary>El primer guardado llega a escribir y falla sin confirmarse.</summary>
    private sealed class FallaTrasElPrimerGuardado : SaveChangesInterceptor
    {
        public int Guardados { get; private set; }

        public override ValueTask<int> SavedChangesAsync(
            SaveChangesCompletedEventData eventData, int result, CancellationToken cancellationToken = default) =>
            ++Guardados == 1 ? throw new TimeoutException("Se cortó antes de confirmar.") : ValueTask.FromResult(result);
    }

    /// <summary>Entre los dos intentos: la primera transacción ya se ha deshecho.</summary>
    private sealed class AntesDeLaSegundaTransaccion(Func<Task> aviso) : DbTransactionInterceptor
    {
        private int _transacciones;

        public override async ValueTask<InterceptionResult<DbTransaction>> TransactionStartingAsync(
            DbConnection connection, TransactionStartingEventData eventData, InterceptionResult<DbTransaction> result,
            CancellationToken cancellationToken = default)
        {
            if (++_transacciones == 2)
                await aviso();
            return result;
        }
    }

    private sealed class ReintentaSiCaduca(ExecutionStrategyDependencies dependencias)
        : ExecutionStrategy(dependencias, maxRetryCount: 2, maxRetryDelay: TimeSpan.FromMilliseconds(1))
    {
        protected override bool ShouldRetryOn(Exception exception) => exception is TimeoutException;
    }

    private sealed class Registro<T>(Action<LogLevel, string> anotar) : ILogger<T>
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            anotar(logLevel, formatter(state, exception));
    }

    private sealed class LiderDeUnCiclo : IEleccionLiderService
    {
        public TaskCompletionSource CicloTerminado { get; private set; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>Solo con el servicio parado.</summary>
        public void EmpezarOtro() => CicloTerminado = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<bool> IntentarEjecutarComoLiderAsync(
            string clave, Func<CancellationToken, Task> trabajo, CancellationToken cancellationToken)
        {
            if (CicloTerminado.Task.IsCompleted)
                return false;
            try
            {
                await trabajo(cancellationToken);
            }
            finally
            {
                CicloTerminado.TrySetResult();
            }

            return true;
        }
    }

    private sealed class Automatizaciones : IRegistroAutomatizacionesService
    {
        /// <summary>Si cada ejecución registrada terminó bien, en orden.</summary>
        public List<bool> Ejecuciones { get; } = [];

        public Task<bool> EstaActivoAsync(string trabajoId, CancellationToken cancellationToken) => Task.FromResult(true);

        public Task RegistrarEjecucionAsync(
            string trabajoId, bool exitosa, CancellationToken cancellationToken,
            string? mensajeError = null, int? elementosEvaluados = null, int? elementosAfectados = null)
        {
            Ejecuciones.Add(exitosa);
            return Task.CompletedTask;
        }
    }

    private sealed class Almacen : IFileStorageService
    {
        public List<string> Subidas { get; } = [];

        public List<string> Borradas { get; } = [];

        public Task<string> GuardarAsync(Stream contenido, string nombreArchivoOriginal, CancellationToken cancellationToken = default)
        {
            Subidas.Add($"{Subidas.Count + 1}-{nombreArchivoOriginal}");
            return Task.FromResult(Subidas[^1]);
        }

        public Task EliminarAsync(string identificador, CancellationToken cancellationToken = default)
        {
            Borradas.Add(identificador);
            return Task.CompletedTask;
        }

        public Task<Stream> AbrirAsync(string identificador, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    /// <summary>Microsoft 365 avisando de dos correos: uno con un adjunto, de un hilo ya abierto, y el primero de otro hilo.</summary>
    public class DosCorreos : AcusesDelLoteTrasUnChoqueTests.GraphQueAnotaDestinos
    {
        public const string DelHilo = "msg-del-hilo";
        public const string ConAcuse = "msg-con-acuse";

        /// <summary>Veces que se ha leído el aviso: una por ingesta.</summary>
        public int Recibidos { get; private set; }

        public Action? AlRecibir { get; set; }

        public bool FallaElSegundo { get; set; }

        public bool FallaElArchivo { get; set; }

        /// <summary>Al pedir el segundo correo, con el primero ya ingerido y sin guardar.</summary>
        public Action? AlLeerElSegundo { get; set; }

        protected override object? Invoke(MethodInfo? metodo, object?[]? argumentos)
        {
            switch (metodo!.Name)
            {
                case nameof(IMicrosoft365GraphClient.ObtenerMensajeAsync) when FallaElSegundo && argumentos!.OfType<string>().Last() == ConAcuse:
                    return Task.FromResult(Result.Fallo<MensajeGraphDto>(Error.Crear("Prueba.NoDisponible", "Microsoft 365 no responde.")));
                case nameof(IMicrosoft365GraphClient.ExtraerMensajeIdsDeNotificacion):
                    Recibidos++;
                    AlRecibir?.Invoke();
                    return (IReadOnlyList<string>)[DelHilo, ConAcuse];
                case nameof(IMicrosoft365GraphClient.ObtenerMensajeAsync):
                    if (argumentos!.OfType<string>().Last() == ConAcuse)
                        AlLeerElSegundo?.Invoke();
                    return Task.FromResult(Result.Exito(argumentos!.OfType<string>().Last() == DelHilo
                        ? new MensajeGraphDto(DelHilo, "hilo-1", "Documentación", "contacto@ejemplo.es", "Gracias", DateTime.UtcNow, [],
                            [new("adjunto-1", "informe.pdf", "application/pdf", 1)])
                        : new MensajeGraphDto(ConAcuse, "hilo-2", "Consulta", "otra@ejemplo.es", "Hola", DateTime.UtcNow, [], [],
                            [new("Authentication-Results", "mx.ejemplo.es; dmarc=pass header.from=ejemplo.es")])));
                case nameof(IMicrosoft365GraphClient.ObtenerContenidoAdjuntoAsync):
                    return Task.FromResult(FallaElArchivo
                        ? Result.Fallo<byte[]>(Error.Crear("Prueba.NoDisponible", "Microsoft 365 no responde."))
                        : Result.Exito(new byte[] { 1 }));
                default:
                    return base.Invoke(metodo, argumentos);
            }
        }
    }

    /// <summary>Meta entregando un documento de un teléfono y, si se pide, otro mensaje detrás.</summary>
    public class UnDocumento : EnviosConCambiosPendientesTests.Proveedor
    {
        public const string Wamid = "wamid-1";

        /// <summary>Veces que se ha leído el aviso: una por ingesta.</summary>
        public int Recibidos { get; private set; }

        public Action? AlRecibir { get; set; }

        public bool LlegaOtro { get; set; }

        /// <summary>Lo que llega detrás es otro documento.</summary>
        public bool LlegaOtroDocumento { get; set; }

        /// <summary>Entre los dos documentos escribe otro teléfono.</summary>
        public string? OtroTelefonoEnMedio { get; set; }

        /// <summary>Al descargar el segundo documento, con el primero ya ingerido y sin guardar.</summary>
        public Action? AlDescargarElSegundo { get; set; }

        /// <summary>Al descargar el primero, con su conversación ya leída.</summary>
        public Action? AlDescargarElPrimero { get; set; }

        public Error? ErrorDelPrimerDocumento { get; set; }

        /// <summary>Cuándo se escribió el primero; nulo, ahora.</summary>
        public DateTime? FechaUtc { get; set; }

        private NotificacionWhatsAppDto Recibir()
        {
            Recibidos++;
            AlRecibir?.Invoke();
            var documento = new MensajeEntranteWhatsAppDto(
                Wamid, Telefono, "Contacto", "document", null, "media-1", "informe.pdf", "application/pdf", FechaUtc ?? DateTime.UtcNow);
            var otro = documento with { Wamid = "wamid-2", MediaId = "media-2" };
            if (OtroTelefonoEnMedio is { } telefono)
                return new("111222333", [documento, documento with { Wamid = "wamid-3", MediaId = "media-3", Telefono = telefono }, otro], []);
            if (LlegaOtroDocumento)
                return new("111222333", [documento, otro], []);
            return new("111222333", LlegaOtro
                ? [documento, new("wamid-2", Telefono, "Contacto", "text", "Es de la obra", null, null, null, DateTime.UtcNow)]
                : [documento], []);
        }

        private Task<Result<MediaDescargadoWhatsAppDto>> Descargar(string mediaId)
        {
            if (mediaId == "media-2")
                AlDescargarElSegundo?.Invoke();
            else
            {
                AlDescargarElPrimero?.Invoke();
                if (ErrorDelPrimerDocumento is { } error)
                    return Task.FromResult(Result.Fallo<MediaDescargadoWhatsAppDto>(error));
            }
            return Task.FromResult(Result.Exito(new MediaDescargadoWhatsAppDto([1], "application/pdf")));
        }

        protected override object? Invoke(MethodInfo? metodo, object?[]? argumentos) => metodo!.Name switch
        {
            nameof(IWhatsAppCloudApiClient.ExtraerNotificacion) => Recibir(),
            nameof(IWhatsAppCloudApiClient.DescargarMediaAsync) => Descargar(argumentos!.OfType<string>().Last()),
            _ => base.Invoke(metodo, argumentos)
        };
    }
}
