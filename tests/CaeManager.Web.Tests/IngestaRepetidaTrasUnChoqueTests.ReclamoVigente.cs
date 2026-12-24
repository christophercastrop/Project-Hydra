using CaeManager.Domain.Integraciones;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace CaeManager.Web.Tests;

/// <summary>
/// Solo el reclamo vigente guarda el final del evento. Aquí nadie toca la conversación: si el guardado choca, es por el evento.
/// </summary>
public partial class IngestaRepetidaTrasUnChoqueTests
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Quien_perdio_el_reclamo_ni_guarda_lo_ingerido_ni_lo_repite(bool deWhatsApp, bool elOtroTermina)
    {
        await SembrarAsync(deWhatsApp);
        (EstadoEventoWebhook, int, DateTime?) delOtro = default;
        _alGuardarLoIngerido = async () => delOtro = await RecuperarYReclamarEnOtroProcesoAsync(elOtroTermina);

        await EjecutarUnCicloAsync(deWhatsApp ? ServicioDeWhatsApp : ServicioDeCorreo);

        _guardados.Should().Equal([EstadoEventoWebhook.Completado], "control: la ingesta se completó y se intentó guardar una vez");
        (deWhatsApp ? Meta.Recibidos : Graph.Recibidos).Should().Be(1, "lo ingiere quien lo reclamó");
        Graph.Respondidos.Should().BeEmpty();
        _avisosDeWhatsApp.Should().Be(0);
        _almacen.Borradas.Should().Equal(_almacen.Subidas, "ningún adjunto confirmado los usa");
        await using var lectura = CrearContexto(_tenant);
        (await IngeridosAsync(lectura)).Should().BeEmpty();
        (await LeerEventoAsync()).Should().Be(delOtro);
    }

    [Fact]
    public async Task Un_fallo_de_quien_perdio_el_reclamo_no_cambia_el_evento()
    {
        await SembrarBuzonAsync();
        Graph.FallaElSegundo = true;
        (EstadoEventoWebhook, int, DateTime?) delOtro = default;
        _alGuardarLoIngerido = async () => delOtro = await RecuperarYReclamarEnOtroProcesoAsync(termina: true);

        await EjecutarUnCicloAsync(ServicioDeCorreo);

        _guardados.Should().Equal([EstadoEventoWebhook.Pendiente], "control: la ingesta falló y se intentó guardar una vez");
        Graph.Recibidos.Should().Be(1);
        (await LeerEventoAsync()).Should().Be(delOtro);
    }

    /// <summary>Aplazar la recuperación cambia la marca de inicio sin quitar el evento a quien lo ingiere.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Un_aplazamiento_durante_la_ingesta_la_repite_una_vez_y_la_termina_el_mismo_reclamo(bool deWhatsApp)
    {
        await SembrarAsync(deWhatsApp);
        _alGuardarLoIngerido = async () =>
        {
            if (_guardados.Count > 1)
                return;
            await using var otro = CrearContexto(_tenant);
            await otro.EventosWebhook.ExecuteUpdateAsync(s => s.SetProperty(e => e.IniciadoEnUtc, DateTime.UtcNow.AddMinutes(1)));
        };

        await EjecutarUnCicloAsync(deWhatsApp ? ServicioDeWhatsApp : ServicioDeCorreo);

        _guardados.Should().Equal([EstadoEventoWebhook.Completado, EstadoEventoWebhook.Completado], "control: el primero choca");
        if (deWhatsApp)
            _avisosDeWhatsApp.Should().Be(1);
        else
            Graph.Respondidos.Should().Equal([DosCorreos.ConAcuse], "un solo acuse");
        await using var lectura = CrearContexto(_tenant);
        (await IngeridosAsync(lectura)).Should().OnlyHaveUniqueItems().And.HaveCount(deWhatsApp ? 1 : 2);
        (await LeerEventoAsync()).Should().Be((EstadoEventoWebhook.Completado, 0, (DateTime?)null));
    }

    [Fact]
    public async Task Liberar_un_retenido_que_ya_se_libero_y_se_reclamo_no_lo_devuelve_a_la_cola()
    {
        await SembrarBuzonAsync();
        await using (var espera = CrearContexto(_tenant))
        {
            (await espera.EventosWebhook.SingleAsync()).EsperarVerificacion(
                "sin verificar", DateTime.UtcNow + EventoWebhook.TopeEsperaVerificacion + TimeSpan.FromMinutes(1));
            await espera.SaveChangesAsync();
        }

        await using var tardio = CrearContexto(_tenant);
        var retenido = await tardio.EventosWebhook.SingleAsync();
        retenido.Estado.Should().Be(EstadoEventoWebhook.Retenido, "control");
        await using (var otro = CrearContexto(_tenant))
        {
            var suyo = await otro.EventosWebhook.SingleAsync();
            suyo.Liberar();
            await otro.SaveChangesAsync();
            suyo.MarcarEnProceso();
            await otro.SaveChangesAsync();
        }

        var delOtro = await LeerEventoAsync();
        retenido.Liberar();
        await tardio.Invoking(c => c.SaveChangesAsync()).Should().ThrowAsync<DbUpdateConcurrencyException>();

        (await LeerEventoAsync()).Should().Be(delOtro);
        delOtro.Estado.Should().Be(EstadoEventoWebhook.Procesando);
    }

    /// <summary>Solo difiere el estado: el evento que se liberó tarde ya está completado, con los mismos intentos y sin marca.</summary>
    [Fact]
    public async Task Liberar_un_retenido_que_otro_ya_completo_choca_solo_por_el_estado()
    {
        await SembrarBuzonAsync();
        await using (var espera = CrearContexto(_tenant))
        {
            (await espera.EventosWebhook.SingleAsync()).EsperarVerificacion(
                "sin verificar", DateTime.UtcNow + EventoWebhook.TopeEsperaVerificacion + TimeSpan.FromMinutes(1));
            await espera.SaveChangesAsync();
        }

        await using var tardio = CrearContexto(_tenant);
        var retenido = await tardio.EventosWebhook.SingleAsync();
        await using (var otro = CrearContexto(_tenant))
        {
            var suyo = await otro.EventosWebhook.SingleAsync();
            suyo.Liberar();
            suyo.MarcarEnProceso();
            suyo.MarcarProcesado();
            await otro.SaveChangesAsync();
        }

        (await LeerEventoAsync()).Should().Be((EstadoEventoWebhook.Completado, retenido.Intentos, retenido.IniciadoEnUtc), "control");
        retenido.Liberar();
        await tardio.Invoking(c => c.SaveChangesAsync()).Should().ThrowAsync<DbUpdateConcurrencyException>();
        (await LeerEventoAsync()).Estado.Should().Be(EstadoEventoWebhook.Completado);
    }

    /// <summary>Solo difieren los intentos: otro proceso lo recuperó y lo reclamó, y escribió la misma marca de inicio.</summary>
    [Fact]
    public async Task Terminar_un_evento_que_otro_recupero_y_reclamo_con_la_misma_marca_choca_solo_por_los_intentos()
    {
        await SembrarBuzonAsync();
        await using var tardio = CrearContexto(_tenant);
        var antiguo = await tardio.EventosWebhook.SingleAsync();
        antiguo.MarcarEnProceso();
        await tardio.SaveChangesAsync();
        await RecuperarYReclamarEnOtroProcesoAsync(termina: false);
        await using (var otro = CrearContexto(_tenant))
            await otro.EventosWebhook.ExecuteUpdateAsync(s => s.SetProperty(e => e.IniciadoEnUtc, antiguo.IniciadoEnUtc));

        var delOtro = await LeerEventoAsync();
        delOtro.Should().Be((antiguo.Estado, antiguo.Intentos + 1, antiguo.IniciadoEnUtc), "control");
        antiguo.MarcarProcesado();
        await tardio.Invoking(c => c.SaveChangesAsync()).Should().ThrowAsync<DbUpdateConcurrencyException>();
        (await LeerEventoAsync()).Should().Be(delOtro);
    }

    private Task SembrarAsync(bool deWhatsApp) => deWhatsApp ? SembrarLineaAsync(conRespuestaDeTriaje: false) : SembrarBuzonAsync();

    private async Task<(EstadoEventoWebhook Estado, int Intentos, DateTime? IniciadoEnUtc)> RecuperarYReclamarEnOtroProcesoAsync(bool termina)
    {
        await using (var otro = CrearContexto(_tenant))
        {
            var suyo = await otro.EventosWebhook.SingleAsync();
            suyo.RecuperarSiEstancado(TimeSpan.Zero, DateTime.UtcNow.AddMinutes(1));
            suyo.Intentos.Should().Be(1, "control: lo recupera");
            await otro.SaveChangesAsync();
            suyo.MarcarEnProceso();
            await otro.SaveChangesAsync();
            if (termina)
            {
                suyo.MarcarProcesado();
                await otro.SaveChangesAsync();
            }
        }

        return await LeerEventoAsync();
    }

    private async Task<(EstadoEventoWebhook Estado, int Intentos, DateTime? IniciadoEnUtc)> LeerEventoAsync()
    {
        await using var lectura = CrearContexto(_tenant);
        var evento = await lectura.EventosWebhook.SingleAsync();
        return (evento.Estado, evento.Intentos, evento.IniciadoEnUtc);
    }
}