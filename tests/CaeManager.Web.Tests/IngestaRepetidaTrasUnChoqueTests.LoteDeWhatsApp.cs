using System.Data.Common;
using CaeManager.Application.Common;
using CaeManager.Application.Comunicaciones.Deteccion;
using CaeManager.Domain.Common;
using CaeManager.Domain.Comunicaciones;
using CaeManager.Domain.Integraciones;
using CaeManager.Infrastructure.Integraciones;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Xunit;

namespace CaeManager.Web.Tests;

/// <summary>
/// Un evento de webhook de WhatsApp con dos mensajes que falla a mitad, o cuya respuesta automática no se registra a la primera: nada se
/// guarda a medias, se avisa una vez de cada mensaje guardado y lo que Meta aceptó no se vuelve a enviar.
/// </summary>
public partial class IngestaRepetidaTrasUnChoqueTests
{
    private const string GuardadoSinAdjunto = "se guardó sin su adjunto";

    private const string SinBuscarUnCasoCritico = "Tampoco se buscó en él un caso crítico";

    private readonly List<string> _trazasDeLaIngesta = [];

    /// <summary>Todo mensaje que se analice deja una alerta crítica.</summary>
    private bool _hayUnCasoCritico;

    /// <summary>La respuesta del COMMIT se pierde y se sabe después que se confirmó.</summary>
    private bool _seRecuperaLaConfirmacion;

    /// <summary>Cuántas veces un corte transitorio deshace el guardado y la operación se vuelve a ejecutar con el contexto vacío.</summary>
    private int _cortesDelGuardado;

    /// <summary>Alguien está cambiando el acceso de quien iba a atender la conversación, y no termina.</summary>
    private bool _elAccesoEstaCambiando;

    /// <summary>La primera transacción se deshace antes de llegar a su operación, y se repite con el contexto vacío.</summary>
    private bool _seDeshaceElPrimerGuardado;
    private int _guardadosDeshechos;

    /// <summary>El guardado llega a enviarse y nunca se conoce su resultado.</summary>
    private bool _noSeSabeSiSeGuardo;

    /// <summary>La consulta de quién puede atender la conversación falla siempre.</summary>
    private bool _noSeSabeQuienPuedeAtender;

    [Theory]
    [InlineData("Integraciones.WhatsApp.ErrorRed")]
    [InlineData("Integraciones.WhatsApp.TiempoAgotado")]
    [InlineData("Integraciones.WhatsApp.Transitorio")]
    public async Task Al_reintentar_la_descarga_se_guarda_el_documento_y_se_responde_una_sola_vez(string codigo)
    {
        await SembrarLineaAsync(conRespuestaDeTriaje: true);
        Meta.ErrorDelPrimerDocumento = Error.Crear(codigo, "El documento todavía no está disponible.");

        await EjecutarUnCicloAsync(ServicioDeWhatsApp);

        (await LeerIngestaAsync()).Should().Be(new Ingesta(EstadoEventoWebhook.Pendiente, Intentos: 1, Entrantes: 0, Salientes: 0, Adjuntos: 0));
        _avisosDeWhatsApp.Should().Be(0);
        Meta.Aceptados.Should().Be(0);

        Meta.ErrorDelPrimerDocumento = null;
        await RetomarElDeWhatsAppAsync(yaNoFalla: true);

        (await LeerIngestaAsync()).Should().Be(new Ingesta(EstadoEventoWebhook.Completado, Intentos: 1, Entrantes: 1, Salientes: 1, Adjuntos: 1));
        _avisosDeWhatsApp.Should().Be(1);
        Meta.Aceptados.Should().Be(1);
        await using var lectura = CrearContexto(_tenant);
        var entrante = await lectura.Mensajes.SingleAsync(m => m.MensajeExternoId == UnDocumento.Wamid);
        (await lectura.AdjuntosMensaje.SingleAsync()).MensajeId.Should().Be(entrante.Id);
    }

    [Fact]
    public async Task Si_al_reintentar_se_confirma_que_el_archivo_supera_el_limite_se_conserva_el_mensaje()
    {
        await SembrarLineaAsync(conRespuestaDeTriaje: false);
        Meta.ErrorDelPrimerDocumento = Error.Crear("Integraciones.WhatsApp.ErrorRed", "No pudimos conectar con Meta.");
        await EjecutarUnCicloAsync(ServicioDeWhatsApp);
        (await LeerIngestaAsync()).Should().Be(new Ingesta(EstadoEventoWebhook.Pendiente, Intentos: 1, Entrantes: 0, Salientes: 0, Adjuntos: 0));

        Meta.ErrorDelPrimerDocumento = Error.Crear("Integraciones.WhatsApp.MediaDemasiadoGrande", "El adjunto supera el tamaño máximo admitido.");
        await RetomarElDeWhatsAppAsync(yaNoFalla: false);

        (await LeerIngestaAsync()).Should().Be(new Ingesta(EstadoEventoWebhook.Completado, Intentos: 1, Entrantes: 1, Salientes: 0, Adjuntos: 0));
        _avisosDeWhatsApp.Should().Be(1);
        await using var lectura = CrearContexto(_tenant);
        (await lectura.Mensajes.SingleAsync(m => m.MensajeExternoId == UnDocumento.Wamid)).CuerpoHtml.Should().Contain("informe.pdf");
    }

    [Fact]
    public async Task Si_falla_el_segundo_mensaje_de_WhatsApp_no_se_guarda_nada_a_medias_y_al_retomarlo_entran_enteros()
    {
        await SembrarLineaAsync(conRespuestaDeTriaje: false);
        FallaAlDescargarElSegundo();

        await EjecutarUnCicloAsync(ServicioDeWhatsApp);

        (await LeerIngestaAsync()).Should().Be(new Ingesta(EstadoEventoWebhook.Pendiente, Intentos: 1, Entrantes: 0, Salientes: 0, Adjuntos: 0));
        _avisosDeWhatsApp.Should().Be(0);
        _almacen.Subidas.Should().ContainSingle("control: el primero se descargó");
        _almacen.Borradas.Should().Equal(_almacen.Subidas, "ningún mensaje guardado lo usa");

        await RetomarElDeWhatsAppAsync(yaNoFalla: true);

        (await LeerIngestaAsync()).Should().Be(new Ingesta(EstadoEventoWebhook.Completado, Intentos: 1, Entrantes: 2, Salientes: 0, Adjuntos: 2));
        _avisosDeWhatsApp.Should().Be(2);
        _almacen.Borradas.Should().ContainSingle("lo de esta ingesta se conserva");
    }

    /// <summary>Un mensaje que falla siempre no puede arrastrar a los demás cuando el evento se descarte.</summary>
    [Fact]
    public async Task Si_el_segundo_mensaje_de_WhatsApp_vuelve_a_fallar_el_primero_ya_queda_guardado_y_avisado_una_vez()
    {
        await SembrarLineaAsync(conRespuestaDeTriaje: false);
        FallaAlDescargarElSegundo();
        await EjecutarUnCicloAsync(ServicioDeWhatsApp);

        await RetomarElDeWhatsAppAsync(yaNoFalla: false);

        (await LeerIngestaAsync()).Should().Be(new Ingesta(EstadoEventoWebhook.Pendiente, Intentos: 2, Entrantes: 1, Salientes: 0, Adjuntos: 1));
        _avisosDeWhatsApp.Should().Be(1);

        await RetomarElDeWhatsAppAsync(yaNoFalla: true);

        (await LeerIngestaAsync()).Should().Be(new Ingesta(EstadoEventoWebhook.Completado, Intentos: 2, Entrantes: 2, Salientes: 0, Adjuntos: 2));
        _avisosDeWhatsApp.Should().Be(2);
    }

    [Fact]
    public async Task Si_falla_el_segundo_mensaje_tras_la_respuesta_automatica_se_avisa_del_primero_y_no_se_responde_otra_vez()
    {
        await SembrarLineaAsync(conRespuestaDeTriaje: true);
        FallaAlDescargarElSegundo();

        await EjecutarUnCicloAsync(ServicioDeWhatsApp);

        (await LeerIngestaAsync()).Should().Be(new Ingesta(EstadoEventoWebhook.Pendiente, Intentos: 1, Entrantes: 1, Salientes: 1, Adjuntos: 1));
        _avisosDeWhatsApp.Should().Be(1, "el primero se guardó antes de responder");
        _almacen.Borradas.Should().BeEmpty("el archivo es de un mensaje guardado");

        await RetomarElDeWhatsAppAsync(yaNoFalla: true);

        (await LeerIngestaAsync()).Should().Be(new Ingesta(EstadoEventoWebhook.Completado, Intentos: 1, Entrantes: 2, Salientes: 1, Adjuntos: 2));
        _avisosDeWhatsApp.Should().Be(2);
        Meta.Aceptados.Should().Be(1);
    }

    /// <summary>Alguien se asigna la conversación mientras Meta acepta la respuesta automática.</summary>
    [Fact]
    public async Task Si_la_conversacion_cambia_mientras_sale_la_respuesta_automatica_se_registra_sin_volver_a_enviarla()
    {
        await SembrarLineaAsync(conRespuestaDeTriaje: true);
        Meta.AlAceptar = async () =>
        {
            await using (var otro = CrearContexto(_tenant))
                _hiloId = (await otro.Conversaciones.SingleAsync(c => c.TelefonoContacto == Telefono)).Id;
            await CambiarElHiloAsync();
        };

        await EjecutarUnCicloAsync(ServicioDeWhatsApp);

        (await LeerIngestaAsync()).Should().Be(new Ingesta(EstadoEventoWebhook.Completado, Intentos: 0, Entrantes: 1, Salientes: 1, Adjuntos: 1));
        _avisosDeWhatsApp.Should().Be(1);
        Meta.Aceptados.Should().Be(1);
        _automatizaciones.Ejecuciones.Should().Equal(true);
    }

    [Fact]
    public async Task Si_la_respuesta_automatica_no_se_puede_registrar_el_evento_se_completa_y_no_se_vuelve_a_enviar()
    {
        await SembrarLineaAsync(conRespuestaDeTriaje: true);
        await using (var contexto = CrearContexto(_tenant))
            await contexto.Database.ExecuteSqlRawAsync("""
                CREATE TRIGGER "SinSalientes" BEFORE INSERT ON "Mensajes" WHEN NEW."MensajeExternoId" = 'wamid.enviado'
                BEGIN SELECT RAISE(ABORT, 'no se admite'); END;
                """);

        await EjecutarUnCicloAsync(ServicioDeWhatsApp);

        (await LeerIngestaAsync()).Should().Be(new Ingesta(EstadoEventoWebhook.Completado, Intentos: 0, Entrantes: 1, Salientes: 0, Adjuntos: 1));
        _avisosDeWhatsApp.Should().Be(1);
        Meta.Aceptados.Should().Be(1);
    }

    /// <summary>El guardado final no se confirma, pero el primer mensaje ya constaba: al retomarlo se salta y no se avisaría de él.</summary>
    [Fact]
    public async Task Si_falla_el_guardado_final_tras_la_respuesta_automatica_se_avisa_de_lo_que_ya_constaba()
    {
        await SembrarLineaAsync(conRespuestaDeTriaje: true);
        Meta.LlegaOtro = true;
        _alGuardarLoIngerido = () => throw new InvalidOperationException("No se puede guardar.");

        await EjecutarUnCicloAsync(ServicioDeWhatsApp);

        (await LeerIngestaAsync()).Should().Be(new Ingesta(EstadoEventoWebhook.Procesando, Intentos: 0, Entrantes: 1, Salientes: 1, Adjuntos: 1));
        _avisosDeWhatsApp.Should().Be(1);

        _alGuardarLoIngerido = () => Task.CompletedTask;
        await RetomarElDeWhatsAppAsync(yaNoFalla: true);

        (await LeerIngestaAsync()).Entrantes.Should().Be(2);
        _avisosDeWhatsApp.Should().Be(2);
        Meta.Aceptados.Should().Be(1);
    }

    [Fact]
    public async Task Si_el_primer_mensaje_de_WhatsApp_falla_siempre_el_siguiente_entra_y_del_primero_queda_su_texto()
    {
        await SembrarLineaAsync(conRespuestaDeTriaje: false);
        Meta.LlegaOtroDocumento = true;
        Meta.AlDescargarElPrimero = () => throw new InvalidOperationException("Falla la descarga.");
        await EjecutarUnCicloAsync(ServicioDeWhatsApp);
        (await LeerIngestaAsync()).Should().Be(new Ingesta(EstadoEventoWebhook.Pendiente, Intentos: 1, Entrantes: 0, Salientes: 0, Adjuntos: 0));

        for (var intentos = 2; intentos < EventoWebhook.MaximoIntentos; intentos++)
        {
            await RetomarElDeWhatsAppAsync(yaNoFalla: false);

            (await LeerIngestaAsync()).Should().Be(new Ingesta(EstadoEventoWebhook.Pendiente, intentos, Entrantes: 1, Salientes: 0, Adjuntos: 1));
            _avisosDeWhatsApp.Should().Be(1, "del segundo, una sola vez");
        }
        _trazasDeLaIngesta.Should().NotContain(t => t.Contains(GuardadoSinAdjunto));

        await RetomarElDeWhatsAppAsync(yaNoFalla: false);

        (await LeerIngestaAsync()).Should().Be(new Ingesta(
            EstadoEventoWebhook.DescartadoDefinitivo, EventoWebhook.MaximoIntentos, Entrantes: 2, Salientes: 0, Adjuntos: 1));
        _avisosDeWhatsApp.Should().Be(2);
        _almacen.Subidas.Should().ContainSingle();
        _almacen.Borradas.Should().BeEmpty();
        _trazasDeLaIngesta.Should().ContainSingle(t => t.Contains(GuardadoSinAdjunto));
    }

    [Fact]
    public async Task En_el_ultimo_intento_el_documento_se_guarda_sin_asignar_si_la_carga_del_grupo_no_esta_disponible()
    {
        await SembrarLineaAsync(conRespuestaDeTriaje: true);
        await using (var siembra = CrearContexto(_tenant))
        {
            var linea = await siembra.LineasWhatsApp.SingleAsync();
            linea.ConfigurarAsignacion(ModoAsignacionLinea.PoolInbound, null);
            linea.ReemplazarMiembrosPool([Guid.NewGuid()]);
            var evento = await siembra.EventosWebhook.SingleAsync();
            for (var i = 1; i < EventoWebhook.MaximoIntentos; i++)
                evento.RegistrarFallo("Lectura pendiente.");
            evento.MarcarEnProceso();
            await siembra.SaveChangesAsync();
        }

        var carga = new CargaDisponibleDesdeLaSegundaLectura();
        await using (var contexto = CrearContexto(new TenantActualAmbiental { TenantId = _tenant }, [carga], []))
        {
            var servicio = IngestaEnUnaConversacionCargadaTests.IngestaDeWhatsApp(contexto, _meta, _almacen);
            await servicio.ProcesarAsync(await contexto.EventosWebhook.SingleAsync(), CancellationToken.None);
            await contexto.SaveChangesAsync();
        }

        carga.Lecturas.Should().Be(1);
        (await LeerIngestaAsync()).Should().Be(new Ingesta(
            EstadoEventoWebhook.Completado, EventoWebhook.MaximoIntentos - 1, Entrantes: 1, Salientes: 1, Adjuntos: 1));
        await using var lectura = CrearContexto(_tenant);
        var entrante = await lectura.Mensajes.SingleAsync(m => m.MensajeExternoId == UnDocumento.Wamid);
        var hilo = await lectura.Conversaciones.SingleAsync(c => c.Id == entrante.ConversacionId);
        hilo.EjecutivoAsignadoId.Should().BeNull();
        var adjunto = await lectura.AdjuntosMensaje.SingleAsync(a => a.MensajeId == entrante.Id);
        adjunto.NombreArchivo.Should().Be("informe.pdf");
        _almacen.Subidas.Should().ContainSingle().Which.Should().Be(adjunto.ArchivoUrl);
    }

    private sealed class CargaDisponibleDesdeLaSegundaLectura : DbCommandInterceptor
    {
        public int Lecturas { get; private set; }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains("GROUP BY", StringComparison.Ordinal)
                && command.CommandText.Contains(nameof(Conversacion.EjecutivoAsignadoId), StringComparison.Ordinal)
                && ++Lecturas == 1)
                throw new TimeoutException();

            return ValueTask.FromResult(result);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task En_el_ultimo_intento_queda_el_mensaje_que_falla_sin_adjunto_ni_respuesta_automatica(bool devuelveError)
    {
        await SembrarLineaAsync(conRespuestaDeTriaje: true);
        await using (var contexto = CrearContexto(_tenant))
            await contexto.EventosWebhook.ExecuteUpdateAsync(s => s.SetProperty(e => e.Intentos, EventoWebhook.MaximoIntentos - 1));
        if (devuelveError)
            Meta.ErrorDelPrimerDocumento = Error.Crear("Integraciones.WhatsApp.TiempoAgotado", "Meta no respondió a tiempo.");
        else
            Meta.AlDescargarElPrimero = () => throw new InvalidOperationException("Falla la descarga.");

        await EjecutarUnCicloAsync(ServicioDeWhatsApp);

        (await LeerIngestaAsync()).Should().Be(new Ingesta(
            EstadoEventoWebhook.DescartadoDefinitivo, EventoWebhook.MaximoIntentos, Entrantes: 1, Salientes: 0, Adjuntos: 0));
        await using var lectura = CrearContexto(_tenant);
        (await lectura.Mensajes.SingleAsync(m => m.Id != _mensajeEntranteId)).CuerpoHtml.Should().Contain("informe.pdf");
        _avisosDeWhatsApp.Should().Be(1);
        Meta.Aceptados.Should().Be(0);
        _trazasDeLaIngesta.Should().ContainSingle(t => t.Contains(GuardadoSinAdjunto));
    }

    /// <summary>Tras el último intento nadie vuelve a mirar el mensaje: un adjunto que no se descarga no puede callar un caso crítico.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task En_el_ultimo_intento_se_busca_un_caso_critico_y_si_no_se_puede_guardar_queda_el_mensaje_y_su_rastro(bool laAlertaSeGuarda)
    {
        await SembrarLineaAsync(conRespuestaDeTriaje: true);
        await using (var contexto = CrearContexto(_tenant))
        {
            await contexto.EventosWebhook.ExecuteUpdateAsync(s => s.SetProperty(e => e.Intentos, EventoWebhook.MaximoIntentos - 1));
            if (!laAlertaSeGuarda)
                await contexto.Database.ExecuteSqlRawAsync("""
                    CREATE TRIGGER "SinAlertas" BEFORE INSERT ON "AlertasCriticasConversacion"
                    BEGIN SELECT RAISE(ABORT, 'no se admite'); END;
                    """);
        }
        _hayUnCasoCritico = true;
        Meta.AlDescargarElPrimero = () => throw new InvalidOperationException("Falla la descarga.");

        await EjecutarUnCicloAsync(ServicioDeWhatsApp);

        (await LeerIngestaAsync()).Should().Be(new Ingesta(
            EstadoEventoWebhook.DescartadoDefinitivo, EventoWebhook.MaximoIntentos, Entrantes: 1, Salientes: 0, Adjuntos: 0));
        await using var lectura = CrearContexto(_tenant);
        (await lectura.AlertasCriticasConversacion.CountAsync()).Should().Be(laAlertaSeGuarda ? 1 : 0);
        _avisosDeWhatsApp.Should().Be(1);
        _trazasDeLaIngesta.Should().ContainSingle(t => t.Contains(GuardadoSinAdjunto))
            .Which.Contains(SinBuscarUnCasoCritico).Should().Be(!laAlertaSeGuarda);
    }

    /// <summary>El primero ya consta cuando choca el segundo: al repetir la ingesta se salta, así que se avisa de él antes.</summary>
    [Fact]
    public async Task Si_choca_el_segundo_mensaje_se_avisa_del_primero_antes_de_repetir()
    {
        await SembrarLineaAsync(conRespuestaDeTriaje: false);
        await using (var contexto = CrearContexto(_tenant))
            await contexto.EventosWebhook.ExecuteUpdateAsync(s => s.SetProperty(e => e.Intentos, 1));
        Meta.LlegaOtroDocumento = true;
        Meta.AlDescargarElSegundo = () =>
        {
            if (Meta.Recibidos == 1)
                CambiarElHilo();
        };

        await EjecutarUnCicloAsync(ServicioDeWhatsApp);

        Meta.Recibidos.Should().Be(2, "control: se repite");
        (await LeerIngestaAsync()).Should().Be(new Ingesta(EstadoEventoWebhook.Completado, Intentos: 1, Entrantes: 2, Salientes: 0, Adjuntos: 2));
        _avisosDeWhatsApp.Should().Be(2);
        _almacen.Borradas.Should().ContainSingle("el archivo del mensaje que chocó");
    }

    [Fact]
    public async Task Si_la_ingesta_no_puede_ni_anotar_su_fallo_se_avisa_de_lo_que_ya_constaba()
    {
        await SembrarLineaAsync(conRespuestaDeTriaje: true);
        FallaAlDescargarElSegundo();
        _noSePuedeAnotarElFallo = true;

        await EjecutarUnCicloAsync(ServicioDeWhatsApp);

        _errores.Should().ContainSingle("control: la excepción sale de la ingesta");
        (await LeerIngestaAsync()).Should().Be(new Ingesta(EstadoEventoWebhook.Procesando, Intentos: 0, Entrantes: 1, Salientes: 1, Adjuntos: 1));
        _avisosDeWhatsApp.Should().Be(1);
        _almacen.Borradas.Should().BeEmpty();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Si_choca_el_guardado_de_un_mensaje_se_repite_sin_gastar_un_intento_hasta_el_tope(bool chocaSiempre)
    {
        await SembrarLineaAsync(conRespuestaDeTriaje: false);
        await using (var contexto = CrearContexto(_tenant))
            await contexto.EventosWebhook.ExecuteUpdateAsync(s => s.SetProperty(e => e.Intentos, 1));
        Meta.LlegaOtroDocumento = true;
        Meta.AlDescargarElPrimero = () =>
        {
            if (chocaSiempre || Meta.Recibidos == 1)
                CambiarElHilo();
        };

        await EjecutarUnCicloAsync(ServicioDeWhatsApp);

        Meta.Recibidos.Should().Be(chocaSiempre ? IngestaWebhookHostedService.MaximoIngestasPorChoque : 2);
        (await LeerIngestaAsync()).Should().Be(chocaSiempre
            ? new Ingesta(EstadoEventoWebhook.Pendiente, Intentos: 2, Entrantes: 1, Salientes: 0, Adjuntos: 1)
            : new Ingesta(EstadoEventoWebhook.Completado, Intentos: 1, Entrantes: 2, Salientes: 0, Adjuntos: 2));
        _avisosDeWhatsApp.Should().Be(chocaSiempre ? 1 : 2);
        _almacen.Borradas.Should().HaveCount(chocaSiempre ? 3 : 1, "los archivos del mensaje que chocó");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Si_la_confirmacion_se_recupera_tras_perder_la_respuesta_el_evento_se_completa_y_la_respuesta_automatica_consta(bool conRespuesta)
    {
        await SembrarLineaAsync(conRespuesta);
        if (!conRespuesta)
            await using (var contexto = CrearContexto(_tenant))
                await contexto.Conversaciones.Where(c => c.Id == _hiloId).ExecuteDeleteAsync();
        _seRecuperaLaConfirmacion = true;

        await EjecutarUnCicloAsync(ServicioDeWhatsApp);

        (await LeerIngestaAsync()).Should().Be(new Ingesta(
            EstadoEventoWebhook.Completado, Intentos: 0, Entrantes: 1, Salientes: conRespuesta ? 1 : 0, Adjuntos: 1));
        _avisosDeWhatsApp.Should().Be(1);
        Meta.Aceptados.Should().Be(conRespuesta ? 1 : 0);
        _almacen.Borradas.Should().BeEmpty();
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(1, false)]
    [InlineData(0, true)]
    public async Task Si_el_guardado_se_deshace_antes_de_empezar_se_repite_la_ingesta_y_el_mensaje_queda_guardado(int intentos, bool conRespuesta)
    {
        await SembrarLineaAsync(conRespuesta);
        await SinConversacionYConIntentosAsync(intentos);
        _seDeshaceElPrimerGuardado = true;

        await EjecutarUnCicloAsync(ServicioDeWhatsApp);

        (await LeerIngestaAsync()).Should().Be(new Ingesta(
            EstadoEventoWebhook.Completado, intentos, Entrantes: 1, Salientes: conRespuesta ? 1 : 0, Adjuntos: 1));
        _avisosDeWhatsApp.Should().Be(1);
        Meta.Aceptados.Should().Be(conRespuesta ? 1 : 0);
        await SoloQuedaElArchivoDelMensajeAsync();
    }

    [Fact]
    public async Task Si_no_se_sabe_quien_puede_atenderla_el_intento_fallido_no_deja_archivos()
    {
        await SembrarLineaAsync(conRespuestaDeTriaje: true);
        _noSeSabeQuienPuedeAtender = true;

        await EjecutarUnCicloAsync(ServicioDeWhatsApp);

        (await LeerIngestaAsync()).Should().Be(new Ingesta(
            EstadoEventoWebhook.Pendiente, Intentos: 1, Entrantes: 0, Salientes: 0, Adjuntos: 0));
        _almacen.Subidas.Should().NotBeEmpty("control: el documento se llegó a subir");
        _almacen.Borradas.Should().BeEquivalentTo(_almacen.Subidas);
    }

    [Fact]
    public async Task Si_el_guardado_se_envio_y_no_se_conoce_su_resultado_se_conservan_los_archivos()
    {
        await SembrarLineaAsync(conRespuestaDeTriaje: true);
        await SinConversacionYConIntentosAsync(0);
        _noSeSabeSiSeGuardo = true;

        await EjecutarUnCicloAsync(ServicioDeWhatsApp);

        _almacen.Subidas.Should().NotBeEmpty("control: el documento se llegó a subir");
        _almacen.Borradas.Should().BeEmpty("no consta que no se guardara");
        Meta.Aceptados.Should().Be(0);
    }

    [Fact]
    public async Task En_el_ultimo_intento_sin_saber_quien_puede_atenderla_entra_sin_asignar_y_solo_queda_su_archivo()
    {
        await SembrarLineaAsync(conRespuestaDeTriaje: true);
        await SinConversacionYConIntentosAsync(EventoWebhook.MaximoIntentos - 1);
        _noSeSabeQuienPuedeAtender = true;

        await EjecutarUnCicloAsync(ServicioDeWhatsApp);

        (await LeerIngestaAsync()).Should().Be(new Ingesta(
            EstadoEventoWebhook.Completado, EventoWebhook.MaximoIntentos - 1, Entrantes: 1, Salientes: 1, Adjuntos: 1));
        await SoloQuedaElArchivoDelMensajeAsync();
    }

    private async Task SinConversacionYConIntentosAsync(int intentos)
    {
        await using var siembra = CrearContexto(_tenant);
        await siembra.Conversaciones.Where(c => c.Id == _hiloId).ExecuteDeleteAsync();
        await siembra.EventosWebhook.ExecuteUpdateAsync(s => s.SetProperty(e => e.Intentos, intentos));
    }

    private async Task SoloQuedaElArchivoDelMensajeAsync()
    {
        await using var lectura = CrearContexto(_tenant);
        var guardado = (await lectura.AdjuntosMensaje.SingleAsync()).ArchivoUrl;
        _almacen.Subidas.Should().HaveCountGreaterThan(1, "control: se deshizo al menos una vez");
        _almacen.Borradas.Should().BeEquivalentTo(_almacen.Subidas.Where(s => s != guardado));
    }

    [Fact]
    public async Task En_el_ultimo_intento_con_el_acceso_cambiando_el_documento_entra_sin_asignar_y_no_quedan_archivos_sin_mensaje()
    {
        await SembrarLineaAsync(conRespuestaDeTriaje: true);
        await using (var contexto = CrearContexto(_tenant))
            await contexto.EventosWebhook.ExecuteUpdateAsync(s => s.SetProperty(e => e.Intentos, EventoWebhook.MaximoIntentos - 1));
        _elAccesoEstaCambiando = true;

        await EjecutarUnCicloAsync(ServicioDeWhatsApp);

        (await LeerIngestaAsync()).Should().Be(new Ingesta(
            EstadoEventoWebhook.Completado, EventoWebhook.MaximoIntentos - 1, Entrantes: 1, Salientes: 1, Adjuntos: 1));
        Meta.Aceptados.Should().Be(1);
        await using var lectura = CrearContexto(_tenant);
        (await lectura.Conversaciones.SingleAsync(c => c.TelefonoContacto == Telefono)).EjecutivoAsignadoId.Should().BeNull();
        var guardado = (await lectura.AdjuntosMensaje.SingleAsync()).ArchivoUrl;
        _almacen.Subidas.Should().HaveCountGreaterThan(1, "control: se deshizo al menos una vez");
        _almacen.Borradas.Should().BeEquivalentTo(_almacen.Subidas.Where(s => s != guardado));
    }

    /// <summary>Sin su adjunto, y también si no se puede guardar su alerta, el mensaje entra aunque no se sepa quién puede atenderlo.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task En_el_ultimo_intento_con_el_acceso_cambiando_y_sin_la_descarga_el_mensaje_entra_sin_asignar(bool laAlertaSeGuarda)
    {
        await SembrarLineaAsync(conRespuestaDeTriaje: true);
        await using (var contexto = CrearContexto(_tenant))
        {
            await contexto.EventosWebhook.ExecuteUpdateAsync(s => s.SetProperty(e => e.Intentos, EventoWebhook.MaximoIntentos - 1));
            if (!laAlertaSeGuarda)
                await contexto.Database.ExecuteSqlRawAsync("""
                    CREATE TRIGGER "SinAlertas" BEFORE INSERT ON "AlertasCriticasConversacion"
                    BEGIN SELECT RAISE(ABORT, 'no se admite'); END;
                    """);
        }
        _hayUnCasoCritico = true;
        _elAccesoEstaCambiando = true;
        Meta.AlDescargarElPrimero = () => throw new InvalidOperationException("Falla la descarga.");

        await EjecutarUnCicloAsync(ServicioDeWhatsApp);

        (await LeerIngestaAsync()).Should().Be(new Ingesta(
            EstadoEventoWebhook.DescartadoDefinitivo, EventoWebhook.MaximoIntentos, Entrantes: 1, Salientes: 0, Adjuntos: 0));
        await using var lectura = CrearContexto(_tenant);
        (await lectura.Conversaciones.SingleAsync(c => c.TelefonoContacto == Telefono)).EjecutivoAsignadoId.Should().BeNull();
        (await lectura.AlertasCriticasConversacion.CountAsync()).Should().Be(laAlertaSeGuarda ? 1 : 0);
        _avisosDeWhatsApp.Should().Be(1);
    }

    [Fact]
    public async Task Si_un_corte_deshace_el_guardado_se_repite_la_ingesta_y_el_mensaje_entra_una_vez()
    {
        await SembrarLineaAsync(conRespuestaDeTriaje: true);
        _cortesDelGuardado = 1;

        await EjecutarUnCicloAsync(ServicioDeWhatsApp);

        Meta.Recibidos.Should().Be(2, "control: se repite la ingesta y no solo el guardado");
        (await LeerIngestaAsync()).Should().Be(new Ingesta(EstadoEventoWebhook.Completado, Intentos: 0, Entrantes: 1, Salientes: 1, Adjuntos: 1));
        _avisosDeWhatsApp.Should().Be(1);
        Meta.Aceptados.Should().Be(1);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public async Task Dos_mensajes_de_un_telefono_nuevo_en_el_mismo_evento_abren_una_sola_conversacion(int fallosPrevios)
    {
        await SembrarLineaAsync(conRespuestaDeTriaje: false);
        await using (var contexto = CrearContexto(_tenant))
        {
            await contexto.Conversaciones.Where(c => c.Id == _hiloId).ExecuteDeleteAsync();
            await contexto.EventosWebhook.ExecuteUpdateAsync(s => s.SetProperty(e => e.Intentos, fallosPrevios));
        }
        Meta.LlegaOtroDocumento = true;

        await EjecutarUnCicloAsync(ServicioDeWhatsApp);

        (await LeerIngestaAsync()).Should().Be(new Ingesta(
            EstadoEventoWebhook.Completado, fallosPrevios, Entrantes: 2, Salientes: 0, Adjuntos: 2));
        await using var lectura = CrearContexto(_tenant);
        (await lectura.Conversaciones.CountAsync(c => c.TelefonoContacto == Telefono)).Should().Be(1);
    }

    [Fact]
    public async Task Cada_telefono_nuevo_del_mismo_evento_tiene_su_conversacion()
    {
        const string otroTelefono = "34600999888";
        await SembrarLineaAsync(conRespuestaDeTriaje: false);
        await using (var contexto = CrearContexto(_tenant))
            await contexto.Conversaciones.Where(c => c.Id == _hiloId).ExecuteDeleteAsync();
        Meta.OtroTelefonoEnMedio = otroTelefono;

        await EjecutarUnCicloAsync(ServicioDeWhatsApp);

        await using var lectura = CrearContexto(_tenant);
        (await lectura.Conversaciones.Include(c => c.Mensajes).Where(c => c.TelefonoContacto != null).ToListAsync())
            .Select(c => (c.TelefonoContacto, c.Mensajes.Count))
            .Should().BeEquivalentTo([((string?)Telefono, 2), (otroTelefono, 1)]);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public async Task Dos_telefonos_nuevos_del_mismo_evento_se_reparten_entre_el_grupo(int fallosPrevios)
    {
        Guid[] grupo = [Guid.NewGuid(), Guid.NewGuid()];
        await SembrarLineaAsync(conRespuestaDeTriaje: false);
        await using (var contexto = CrearContexto(_tenant))
        {
            await contexto.Conversaciones.Where(c => c.Id == _hiloId).ExecuteDeleteAsync();
            var linea = await contexto.LineasWhatsApp.SingleAsync();
            linea.ConfigurarAsignacion(ModoAsignacionLinea.PoolInbound, null);
            linea.ReemplazarMiembrosPool(grupo);
            await contexto.SaveChangesAsync();
            await contexto.EventosWebhook.ExecuteUpdateAsync(s => s.SetProperty(e => e.Intentos, fallosPrevios));
        }
        Meta.OtroTelefonoEnMedio = "34600999888";

        await EjecutarUnCicloAsync(ServicioDeWhatsApp);

        await using var lectura = CrearContexto(_tenant);
        (await lectura.Conversaciones.Where(c => c.TelefonoContacto != null).Select(c => c.EjecutivoAsignadoId!.Value).ToListAsync())
            .Should().BeEquivalentTo(grupo);
    }

    [Theory]
    [InlineData(23, 1)]
    [InlineData(25, 0)]
    public async Task La_respuesta_automatica_solo_se_envia_dentro_de_las_24_horas(int horas, int respuestas)
    {
        await SembrarLineaAsync(conRespuestaDeTriaje: true);
        Meta.FechaUtc = DateTime.UtcNow.AddHours(-horas);

        await EjecutarUnCicloAsync(ServicioDeWhatsApp);

        (await LeerIngestaAsync()).Should().Be(new Ingesta(
            EstadoEventoWebhook.Completado, Intentos: 0, Entrantes: 1, Salientes: respuestas, Adjuntos: 1));
        Meta.Aceptados.Should().Be(respuestas);
    }

    /// <summary>Como la real tras un corte transitorio: la primera vez se deshace y se vacía el contexto; después se ejecuta otra vez.</summary>
    private sealed class GuardadoRepetido(CaeManagerDbContext contexto, Func<bool> seCorta) : ITransaccionDeComando
    {
        private readonly TransaccionDeComando _real = new(contexto);

        public Task<Result> EjecutarAsync(Func<CancellationToken, Task<Result>> operacion, CancellationToken cancellationToken = default) =>
            _real.EjecutarAsync(operacion, cancellationToken);

        public async Task<Result> EjecutarConRecuperacionAsync(
            Func<CancellationToken, Task<Result>> operacion, CancellationToken cancellationToken = default)
        {
            if (seCorta())
            {
                await using (var transaccion = await contexto.Database.BeginTransactionAsync(cancellationToken))
                {
                    await operacion(cancellationToken);
                    await transaccion.RollbackAsync(cancellationToken);
                }
                contexto.ChangeTracker.Clear();
            }

            return await _real.EjecutarConRecuperacionAsync(operacion, cancellationToken);
        }
    }

    /// <summary>Como la real cuando recupera la confirmación: devuelve lo guardado y deja el contexto vacío.</summary>
    private sealed class ConfirmacionRecuperada(CaeManagerDbContext contexto) : ITransaccionDeComando
    {
        private readonly TransaccionDeComando _real = new(contexto);

        public Task<Result> EjecutarAsync(Func<CancellationToken, Task<Result>> operacion, CancellationToken cancellationToken = default) =>
            _real.EjecutarAsync(operacion, cancellationToken);

        public async Task<Result> EjecutarConRecuperacionAsync(
            Func<CancellationToken, Task<Result>> operacion, CancellationToken cancellationToken = default)
        {
            var resultado = await _real.EjecutarConRecuperacionAsync(operacion, cancellationToken);
            contexto.ChangeTracker.Clear();
            return resultado;
        }
    }

    /// <summary>Como la transacción real tras un corte al abrirla: vacía el contexto y llama a la operación en el segundo intento.</summary>
    private sealed class PrimerGuardadoDeshecho(CaeManagerDbContext contexto, Func<bool> seDeshace) : ITransaccionDeComando
    {
        private readonly TransaccionDeComando _real = new(contexto);

        public Task<Result> EjecutarAsync(Func<CancellationToken, Task<Result>> operacion, CancellationToken cancellationToken = default) =>
            _real.EjecutarAsync(operacion, cancellationToken);

        public Task<Result> EjecutarConRecuperacionAsync(
            Func<CancellationToken, Task<Result>> operacion, CancellationToken cancellationToken = default)
        {
            if (seDeshace())
                contexto.ChangeTracker.Clear();
            return _real.EjecutarConRecuperacionAsync(operacion, cancellationToken);
        }
    }

    /// <summary>La operación termina y la transacción se pierde antes de saber si se confirmó.</summary>
    private sealed class ResultadoDesconocido(CaeManagerDbContext contexto) : ITransaccionDeComando
    {
        private readonly TransaccionDeComando _real = new(contexto);

        public Task<Result> EjecutarAsync(Func<CancellationToken, Task<Result>> operacion, CancellationToken cancellationToken = default) =>
            _real.EjecutarAsync(operacion, cancellationToken);

        public Task<Result> EjecutarConRecuperacionAsync(
            Func<CancellationToken, Task<Result>> operacion, CancellationToken cancellationToken = default) =>
            _real.EjecutarConRecuperacionAsync(async ct =>
            {
                await operacion(ct);
                throw new TimeoutException("Se perdió la respuesta del guardado.");
            }, cancellationToken);
    }

    private sealed class AccesoSinRespuesta : IBloqueoAccesoEfectivo
    {
        public Task<Result<EquipoBloqueado>> BloquearAsync(CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("No se pudo leer el acceso.");

        public Task<Result<EquipoBloqueado>> BloquearCuentaAsync(
            Guid usuarioId, Guid tenantOrigenId, CancellationToken cancellationToken = default) => BloquearAsync(cancellationToken);
    }

    private sealed class AccesoCambiando : IBloqueoAccesoEfectivo
    {
        public Task<Result<EquipoBloqueado>> BloquearAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(Result.Fallo<EquipoBloqueado>(BloqueoAccesoEfectivoErrores.EsperaAgotada));

        public Task<Result<EquipoBloqueado>> BloquearCuentaAsync(
            Guid usuarioId, Guid tenantOrigenId, CancellationToken cancellationToken = default) => BloquearAsync(cancellationToken);
    }

    private void CambiarElHilo() => CambiarElHiloAsync().GetAwaiter().GetResult();

    private void FallaAlDescargarElSegundo()
    {
        Meta.LlegaOtroDocumento = true;
        Meta.AlDescargarElSegundo = () => throw new InvalidOperationException("Falla la descarga.");
    }

    private async Task RetomarElDeWhatsAppAsync(bool yaNoFalla)
    {
        if (yaNoFalla)
            Meta.AlDescargarElSegundo = null;
        await using (var contexto = CrearContexto(_tenant))
            await contexto.EventosWebhook.ExecuteUpdateAsync(s => s
                .SetProperty(e => e.Estado, EstadoEventoWebhook.Pendiente)
                .SetProperty(e => e.SiguienteIntentoEnUtc, (DateTime?)null));
        await EjecutarUnCicloAsync(ServicioDeWhatsApp);
    }

    private sealed class ApuntaUnCasoCritico(CaeManagerDbContext contexto, Guid tenant) : IAlertaCriticaService
    {
        public Task ProcesarAsync(Mensaje mensaje, CancellationToken cancellationToken)
        {
            contexto.Add(new AlertaCriticaConversacion(mensaje, "Texto", "expresión", tenant, DateTime.UtcNow));
            return Task.CompletedTask;
        }
    }

    private sealed record Ingesta(EstadoEventoWebhook Estado, int Intentos, int Entrantes, int Salientes, int Adjuntos);

    /// <summary>Sin contar el mensaje entrante que siembra <see cref="HiloReasignadoEnOtroCircuito"/>.</summary>
    private async Task<Ingesta> LeerIngestaAsync()
    {
        await using var lectura = CrearContexto(_tenant);
        var evento = await lectura.EventosWebhook.SingleAsync();
        return new(
            evento.Estado, evento.Intentos,
            await lectura.Mensajes.CountAsync(m => m.Direccion == DireccionMensaje.Entrante && m.Id != _mensajeEntranteId),
            await lectura.Mensajes.CountAsync(m => m.Direccion == DireccionMensaje.Saliente),
            await lectura.AdjuntosMensaje.CountAsync());
    }
}
