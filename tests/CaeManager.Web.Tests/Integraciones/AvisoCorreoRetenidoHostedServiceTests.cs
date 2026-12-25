using CaeManager.Domain.Integraciones;
using CaeManager.Domain.Notificaciones;
using CaeManager.Infrastructure.Integraciones;
using FluentAssertions;

namespace CaeManager.Web.Tests.Integraciones;

/// <summary>
/// Qué conexiones avisan y qué pasa con el aviso en las vueltas siguientes. Las lecturas y la elección de Administradores,
/// con <c>cae_app_runtime</c>, están en <c>AvisoCorreoRetenidoBajoRlsTests</c>.
/// </summary>
public class AvisoCorreoRetenidoHostedServiceTests
{
    private static readonly TimeSpan Plazo = TimeSpan.FromDays(7);
    private static readonly Guid ConexionId = Guid.NewGuid();
    private static readonly Guid Administrador = Guid.NewGuid();

    [Fact]
    public void Fuera_de_plazo_es_estrictamente_anterior_al_limite()
    {
        var limite = new DateTime(2026, 5, 10, 8, 0, 0, DateTimeKind.Utc);
        var anterior = Evento(EstadoEventoWebhook.Retenido, limite.AddTicks(-1));
        var enElLimite = Evento(EstadoEventoWebhook.Retenido, limite);

        AvisoCorreoRetenidoHostedService.SinTerminarFueraDePlazo(new[] { anterior, enElLimite }.AsQueryable(), limite)
            .Should().Equal(anterior);
    }

    [Fact]
    public void Los_eventos_terminados_no_cuentan()
    {
        var limite = DateTime.UtcNow;
        var eventos = Enum.GetValues<EstadoEventoWebhook>().Select(e => Evento(e, limite.AddDays(-1))).ToList();

        AvisoCorreoRetenidoHostedService.SinTerminarFueraDePlazo(eventos.AsQueryable(), limite).Select(e => e.Estado)
            .Should().BeEquivalentTo([EstadoEventoWebhook.Pendiente, EstadoEventoWebhook.Procesando, EstadoEventoWebhook.Retenido]);
    }

    [Fact]
    public void Solo_avisa_la_conexion_que_tiene_un_Retenido()
    {
        var (conPendiente, sinNada) = (Guid.NewGuid(), Guid.NewGuid());
        var desde = DateTime.UtcNow.AddDays(-9);
        AvisoCorreoRetenidoHostedService.EventosFueraDePlazo[] filas =
        [
            new(ConexionId, EstadoEventoWebhook.Retenido, desde),
            new(conPendiente, EstadoEventoWebhook.Pendiente, desde),
        ];

        Situacion(ConexionId, filas).Should().Match<AvisoCorreoRetenidoHostedService.SituacionConexion>(
            s => s.RetenidoDesdeUtc == desde && !s.OtrosSinTerminar);
        Situacion(conPendiente, filas).Should().Match<AvisoCorreoRetenidoHostedService.SituacionConexion>(
            s => s.RetenidoDesdeUtc == null && s.OtrosSinTerminar);
        Situacion(sinNada, filas).Should().Match<AvisoCorreoRetenidoHostedService.SituacionConexion>(
            s => s.RetenidoDesdeUtc == null && !s.OtrosSinTerminar);
        Sincronizar(Situacion(conPendiente, filas), []).Should().BeEmpty();
    }

    [Fact]
    public void Sin_aviso_previo_se_crea_uno_por_Administrador_con_la_conexion_la_fecha_y_el_enlace()
    {
        var otro = Guid.NewGuid();
        var situacion = Retenido(new DateTime(2026, 5, 10, 8, 0, 0, DateTimeKind.Utc));

        var nuevas = AvisoCorreoRetenidoHostedService.SincronizarAvisos(situacion, [Administrador, otro], [], Plazo);

        nuevas.Select(n => n.UsuarioDestinatarioId).Should().BeEquivalentTo([Administrador, otro]);
        nuevas.Should().OnlyContain(n =>
            n.EventoOrigenId == AvisoCorreoRetenidoHostedService.EventoAviso(ConexionId)
            && n.Mensaje.Contains("El buzón cae@ejemplo.test") && n.Mensaje.Contains("10/05/2026")
            && n.UrlAccion == "/integraciones");
    }

    [Fact]
    public void Una_linea_de_WhatsApp_se_nombra_como_linea()
    {
        var situacion = new AvisoCorreoRetenidoHostedService.SituacionConexion(
            ConexionId, ProveedorIntegracion.WhatsApp, "Línea de guardia", DateTime.UtcNow.AddDays(-9), false);

        Sincronizar(situacion, []).Should().ContainSingle().Which.Mensaje.Should().StartWith("La línea Línea de guardia ");
    }

    [Fact]
    public void El_evento_del_aviso_es_estable_y_distinto_por_conexion()
    {
        AvisoCorreoRetenidoHostedService.EventoAviso(ConexionId).Should().Be(AvisoCorreoRetenidoHostedService.EventoAviso(ConexionId));
        AvisoCorreoRetenidoHostedService.EventoAviso(ConexionId).Should().NotBe(AvisoCorreoRetenidoHostedService.EventoAviso(Guid.NewGuid()));
    }

    [Fact]
    public void Sin_leer_la_vuelta_siguiente_no_crea_otro_ni_lo_presenta_como_nuevo()
    {
        var situacion = Retenido(DateTime.UtcNow.AddDays(-9));
        var aviso = Sincronizar(situacion, []).Single();
        var creada = aviso.CreadaEnUtc;

        Sincronizar(situacion, [aviso]).Should().BeEmpty();

        aviso.Leida.Should().BeFalse();
        aviso.CreadaEnUtc.Should().Be(creada);
    }

    [Fact]
    public void Leido_y_con_el_mismo_correo_retenido_no_se_reabre()
    {
        var situacion = Retenido(DateTime.UtcNow.AddDays(-9));
        var aviso = Sincronizar(situacion, []).Single();
        aviso.MarcarComoLeida();

        Sincronizar(situacion, [aviso]).Should().BeEmpty();

        aviso.Leida.Should().BeTrue();
    }

    [Fact]
    public void Leido_se_reabre_en_la_misma_fila_si_el_mas_antiguo_cumplio_el_plazo_despues_del_aviso()
    {
        var aviso = Sincronizar(Retenido(DateTime.UtcNow.AddDays(-9)), []).Single();
        aviso.MarcarComoLeida();

        // En el instante exacto del aviso ya contaba; un instante después es una retención posterior.
        Sincronizar(Retenido(aviso.CreadaEnUtc - Plazo), [aviso]);
        aviso.Leida.Should().BeTrue();

        Sincronizar(Retenido(aviso.CreadaEnUtc - Plazo + TimeSpan.FromTicks(1)), [aviso]).Should().BeEmpty();
        aviso.Leida.Should().BeFalse();
    }

    [Fact]
    public void Resuelto_se_retira_el_aviso_sin_leer()
    {
        var aviso = Sincronizar(Retenido(DateTime.UtcNow.AddDays(-9)), []).Single();

        Sincronizar(Retenido(null), [aviso]).Should().BeEmpty();

        aviso.Leida.Should().BeTrue();
    }

    [Fact]
    public void Liberado_y_aun_sin_terminar_el_aviso_sin_leer_se_queda()
    {
        var aviso = Sincronizar(Retenido(DateTime.UtcNow.AddDays(-9)), []).Single();

        Sincronizar(Retenido(null) with { OtrosSinTerminar = true }, [aviso]).Should().BeEmpty();

        aviso.Leida.Should().BeFalse();
    }

    [Fact]
    public void A_quien_deja_de_ser_Administrador_se_le_elimina_el_aviso_sin_leer_y_al_volver_se_le_crea_otro()
    {
        var situacion = Retenido(DateTime.UtcNow.AddDays(-9));
        var aviso = Sincronizar(situacion, []).Single();

        AvisoCorreoRetenidoHostedService.SinLeerDeQuienYaNoEsDestinatario(situacion, [Administrador], [aviso]).Should().BeEmpty();
        AvisoCorreoRetenidoHostedService.SincronizarAvisos(situacion, [], [aviso], Plazo).Should().BeEmpty();
        AvisoCorreoRetenidoHostedService.SinLeerDeQuienYaNoEsDestinatario(situacion, [], [aviso]).Should().Equal(aviso);
        aviso.Leida.Should().BeFalse("se elimina la fila; darla por leída impediría avisar a quien vuelve");

        Sincronizar(situacion, []).Should().ContainSingle().Which.UsuarioDestinatarioId.Should().Be(Administrador);
    }

    [Fact]
    public void El_aviso_leido_de_quien_deja_de_ser_Administrador_conserva_su_fila_y_no_se_repite_al_volver()
    {
        var situacion = Retenido(DateTime.UtcNow.AddDays(-9));
        var aviso = Sincronizar(situacion, []).Single();
        aviso.MarcarComoLeida();

        AvisoCorreoRetenidoHostedService.SinLeerDeQuienYaNoEsDestinatario(situacion, [], [aviso]).Should().BeEmpty();
        Sincronizar(situacion, [aviso]).Should().BeEmpty();
        aviso.Leida.Should().BeTrue();
    }

    private static IReadOnlyList<NotificacionUsuario> Sincronizar(
        AvisoCorreoRetenidoHostedService.SituacionConexion situacion, IReadOnlyCollection<NotificacionUsuario> existentes) =>
        AvisoCorreoRetenidoHostedService.SincronizarAvisos(situacion, [Administrador], existentes, Plazo);

    private static AvisoCorreoRetenidoHostedService.SituacionConexion Retenido(DateTime? desdeUtc) =>
        new(ConexionId, ProveedorIntegracion.Microsoft365, "cae@ejemplo.test", desdeUtc, OtrosSinTerminar: false);

    private static AvisoCorreoRetenidoHostedService.SituacionConexion Situacion(
        Guid conexionId, AvisoCorreoRetenidoHostedService.EventosFueraDePlazo[] filas) =>
        AvisoCorreoRetenidoHostedService.Situacion(conexionId, ProveedorIntegracion.Microsoft365, "cae@ejemplo.test", filas);

    private static EventoWebhook Evento(EstadoEventoWebhook estado, DateTime recibidoUtc)
    {
        var evento = new EventoWebhook(ConexionId, "{}");
        typeof(EventoWebhook).GetProperty(nameof(EventoWebhook.Estado))!.SetValue(evento, estado);
        typeof(EventoWebhook).GetProperty(nameof(EventoWebhook.FechaRecepcionUtc))!.SetValue(evento, recibidoUtc);
        return evento;
    }
}
