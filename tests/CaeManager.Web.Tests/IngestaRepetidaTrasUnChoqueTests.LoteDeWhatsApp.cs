using CaeManager.Application.Comunicaciones.Deteccion;
using CaeManager.Domain.Comunicaciones;
using CaeManager.Domain.Integraciones;
using CaeManager.Infrastructure.Integraciones;
using CaeManager.Infrastructure.Persistence;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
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
    public async Task En_el_ultimo_intento_queda_el_mensaje_que_falla_sin_adjunto_ni_respuesta_automatica()
    {
        await SembrarLineaAsync(conRespuestaDeTriaje: true);
        await using (var contexto = CrearContexto(_tenant))
            await contexto.EventosWebhook.ExecuteUpdateAsync(s => s.SetProperty(e => e.Intentos, EventoWebhook.MaximoIntentos - 1));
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