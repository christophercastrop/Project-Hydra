using System.Data.Common;
using CaeManager.Application.BandejaSalida;
using CaeManager.Application.Common;
using CaeManager.Domain.BandejaSalida;
using CaeManager.Domain.Common;
using CaeManager.Domain.Comunicaciones;
using CaeManager.Infrastructure.Integraciones;
using CaeManager.Infrastructure.Persistence;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Xunit;

namespace CaeManager.Web.Tests;

public partial class IngestaRepetidaTrasUnChoqueTests
{
    private bool _perderConfirmacion;
    private int _cortesTrasCommit;
    private bool _sinLecturaDeSalidas;
    private readonly CorteDeReserva _corteDeReserva = new();

    [Fact]
    public async Task Si_se_pierde_la_confirmacion_de_la_reserva_solo_su_propietario_envia()
    {
        await SembrarLineaAsync(conRespuestaDeTriaje: true);
        _corteDeReserva.Activo = true;

        await EjecutarUnCicloAsync(ServicioDeWhatsApp);
        await RecuperarDosVecesAsync(2);

        _corteDeReserva.Cortes.Should().Be(2, "uno por cada reserva confirmada");
        Meta.Aceptados.Should().Be(1);
        _avisosDeWhatsApp.Should().Be(1);
    }

    [Fact]
    public async Task El_despacho_que_coincide_con_la_aceptacion_de_Meta_no_repite_el_triaje_aun_sin_saliente_local()
    {
        await SembrarLineaAsync(conRespuestaDeTriaje: true);
        var despachoTerminado = false;
        Meta.AlAceptar = async () =>
        {
            Meta.AlAceptar = null;
            await RecuperarDosVecesAsync(2, triajeEnCurso: true);
            despachoTerminado = true;
        };

        await EjecutarUnCicloAsync(ServicioDeWhatsApp);

        despachoTerminado.Should().BeTrue();
        await RecuperarDosVecesAsync(2);
        Meta.Aceptados.Should().Be(1);
        _avisosDeWhatsApp.Should().Be(1);
        await using var lectura = CrearContexto(_tenant);
        (await lectura.Mensajes.CountAsync(m => m.Direccion == DireccionMensaje.Saliente)).Should().Be(1);
    }

    [Fact]
    public async Task El_rollback_del_entrante_no_autoriza_ninguna_salida()
    {
        await SembrarLineaAsync(conRespuestaDeTriaje: true);
        _noSeSabeSiSeGuardo = true;

        await EjecutarUnCicloAsync(ServicioDeWhatsApp);

        await using var lectura = CrearContexto(_tenant);
        (await IngeridosAsync(lectura)).Should().BeEmpty();
        (await lectura.EventosBandejaSalida.AnyAsync()).Should().BeFalse();
        Meta.Aceptados.Should().Be(0);
        _avisosDeWhatsApp.Should().Be(0);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Confirmacion_incierta_del_entrante_con_triaje_no_pierde_ni_repite_respuesta_ni_aviso(bool lecturaAplazada)
    {
        await SembrarLineaAsync(conRespuestaDeTriaje: true);
        _perderConfirmacion = true;
        _sinLecturaDeSalidas = lecturaAplazada;

        await EjecutarUnCicloAsync(ServicioDeWhatsApp);

        _cortesTrasCommit.Should().Be(1);
        await using var lectura = CrearContexto(_tenant);
        (await IngeridosAsync(lectura)).Should().Equal(UnDocumento.Wamid);
        _almacen.Borradas.Should().BeEmpty();
        Meta.Aceptados.Should().Be(lecturaAplazada ? 0 : 1);
        _avisosDeWhatsApp.Should().Be(lecturaAplazada ? 0 : 1);

        await RecuperarDosVecesAsync(2);
        await SembrarOtroPendienteAsync();
        await EjecutarUnCicloAsync(ServicioDeWhatsApp);

        Meta.Aceptados.Should().Be(1);
        _avisosDeWhatsApp.Should().Be(1);
        (await lectura.Mensajes.SingleAsync(m => m.Direccion == DireccionMensaje.Saliente)).EsAutomatico.Should().BeTrue();
        (await IngeridosAsync(lectura)).Should().Equal(UnDocumento.Wamid);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    public async Task Confirmacion_incierta_del_guardado_final_recupera_una_sola_vez_el_acuse_o_el_aviso(
        bool deWhatsApp, bool lecturaAplazada)
    {
        if (deWhatsApp)
            await SembrarLineaAsync(conRespuestaDeTriaje: false);
        else
            await SembrarBuzonAsync();
        _sinLecturaDeSalidas = lecturaAplazada;
        _alConfirmarLoIngerido = () =>
        {
            _cortesTrasCommit++;
            throw new TimeoutException("La base confirmó el guardado final, pero se perdió la respuesta.");
        };

        await EjecutarUnCicloAsync(deWhatsApp ? ServicioDeWhatsApp : ServicioDeCorreo);

        _cortesTrasCommit.Should().Be(1);
        await using var lectura = CrearContexto(_tenant);
        (await IngeridosAsync(lectura)).Should().BeEquivalentTo(
            deWhatsApp ? [UnDocumento.Wamid] : new[] { DosCorreos.DelHilo, DosCorreos.ConAcuse });
        _avisosDeWhatsApp.Should().Be(deWhatsApp && !lecturaAplazada ? 1 : 0);
        Graph.Respondidos.Should().HaveCount(!deWhatsApp && !lecturaAplazada ? 1 : 0);

        await RecuperarDosVecesAsync(1);
        _alConfirmarLoIngerido = () => Task.CompletedTask;
        await SembrarOtroPendienteAsync();
        await EjecutarUnCicloAsync(deWhatsApp ? ServicioDeWhatsApp : ServicioDeCorreo);

        Meta.Aceptados.Should().Be(0);
        _avisosDeWhatsApp.Should().Be(deWhatsApp ? 1 : 0);
        if (deWhatsApp)
            Graph.Respondidos.Should().BeEmpty();
        else
            Graph.Respondidos.Should().Equal(DosCorreos.ConAcuse);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Una_reserva_sin_resultado_no_se_da_por_entregada_ni_se_repite(bool deWhatsApp)
    {
        if (deWhatsApp)
            await SembrarLineaAsync(conRespuestaDeTriaje: false);
        else
            await SembrarBuzonAsync();
        _sinLecturaDeSalidas = true;
        await EjecutarUnCicloAsync(deWhatsApp ? ServicioDeWhatsApp : ServicioDeCorreo);
        _sinLecturaDeSalidas = false;

        using var actor = AmbitoActorAuditoria.EstablecerSistema();
        using var tenant = AmbitoTenantExplicito.Establecer(_tenant);
        await using var bd = CrearContexto(_tenant);
        var evento = await bd.EventosBandejaSalida.SingleAsync(e => e.Tipo == SalidaIngesta.TipoEstable);
        await using var servicios = Servicios();
        var ambitos = servicios.GetRequiredService<IServiceScopeFactory>();
        var intento = new SalidasIngesta.IntentoSalida(ambitos, _tenant, () => Task.FromResult<Guid?>(evento.Id));
        (await intento.ReservarAsync()).Should().BeTrue();

        // El proceso desaparece justo después de la reserva. El despacho no sabe si alcanzó al proveedor.
        var suscriptor = CrearSuscriptor(ambitos, bd);
        var leido = new EventoBandejaSalidaLeido(evento.Id, evento.Tipo, evento.VersionEsquema,
            evento.AgregadoId, evento.Payload, evento.OcurridoEnUtc);
        Func<Task> recuperar = () => suscriptor.ProcesarAsync(leido, CancellationToken.None);
        await recuperar.Should().ThrowAsync<ResultadoSalidaInciertoException>();
        await recuperar.Should().ThrowAsync<ResultadoSalidaInciertoException>();
        (await bd.ProcesamientosEventoBandejaSalida.SingleAsync()).Suscriptor.Should().Be(SalidasIngesta.Intento);
        _avisosDeWhatsApp.Should().Be(0);
        Graph.Respondidos.Should().BeEmpty();
    }

    private static SuscriptorSalidasIngesta CrearSuscriptor(IServiceScopeFactory ambitos, CaeManagerDbContext bd) =>
        new(ambitos, bd,
            Options.Create(new Microsoft365GraphOptions { ClientId = "prueba", ClientSecret = "prueba", UrlPublicaBase = "https://ejemplo.test" }),
            Options.Create(new WhatsAppCloudApiOptions { AppSecret = "prueba", VerifyToken = "prueba" }));

    private async Task RecuperarDosVecesAsync(int esperadas, bool triajeEnCurso = false)
    {
        _sinLecturaDeSalidas = false;
        using var actor = AmbitoActorAuditoria.EstablecerSistema();
        using var tenant = AmbitoTenantExplicito.Establecer(_tenant);
        await using var lectura = CrearContexto(_tenant);
        var salidas = await lectura.EventosBandejaSalida.AsNoTracking().Where(e => e.Tipo == SalidaIngesta.TipoEstable).ToListAsync();
        salidas.Should().HaveCount(esperadas);
        for (var intento = 0; intento < 2; intento++)
        {
            await using var servicios = Servicios();
            var suscriptor = CrearSuscriptor(servicios.GetRequiredService<IServiceScopeFactory>(), lectura);
            foreach (var e in salidas)
            {
                Func<Task> recuperar = () => suscriptor.ProcesarAsync(new EventoBandejaSalidaLeido(
                    e.Id, e.Tipo, e.VersionEsquema, e.AgregadoId, e.Payload, e.OcurridoEnUtc), CancellationToken.None);
                if (triajeEnCurso && System.Text.Json.JsonSerializer.Deserialize<SalidaIngesta>(e.Payload)!.Efecto == EfectoIngesta.Triaje)
                    await recuperar.Should().ThrowAsync<ResultadoSalidaInciertoException>();
                else
                    await recuperar();
            }
        }

        var marcas = await lectura.ProcesamientosEventoBandejaSalida.ToListAsync();
        marcas.Where(m => m.Suscriptor == SalidasIngesta.Intento).Select(m => m.EventoId)
            .Should().BeEquivalentTo(salidas.Select(s => s.Id));
        marcas.Count(m => m.Suscriptor == SalidasIngesta.Fin).Should().Be(triajeEnCurso ? esperadas - 1 : esperadas);
        marcas.Should().OnlyContain(m => m.Suscriptor == SalidasIngesta.Intento || m.Suscriptor == SalidasIngesta.Fin);
    }

    private sealed class ConfirmadaSinRespuesta(CaeManagerDbContext contexto, Action corte) : ITransaccionDeComando
    {
        private readonly TransaccionDeComando _real = new(contexto);

        public async Task<Result> EjecutarAsync(Func<CancellationToken, Task<Result>> operacion, CancellationToken cancellationToken = default)
        {
            await _real.EjecutarConRecuperacionAsync(operacion, cancellationToken);
            contexto.ChangeTracker.Clear();
            corte();
            throw new ConfirmacionDeComandoInciertaException(new TimeoutException());
        }
    }

    private sealed class CorteDeReserva : SaveChangesInterceptor
    {
        public bool Activo { get; set; }
        public int Cortes { get; private set; }

        public override ValueTask<int> SavedChangesAsync(
            SaveChangesCompletedEventData eventData, int result, CancellationToken cancellationToken = default)
        {
            if (Activo && eventData.Context!.ChangeTracker.Entries<ProcesamientoEventoBandejaSalida>()
                .Any(e => e.Entity.Suscriptor == SalidasIngesta.Intento))
            {
                Cortes++;
                throw new TimeoutException("La reserva se confirmó sin respuesta.");
            }
            return ValueTask.FromResult(result);
        }
    }

    private sealed class CorteDeLectura(Func<bool> cortada) : DbCommandInterceptor
    {
        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            if (cortada() && command.CommandText.Contains("FROM \"EventosBandejaSalida\"", StringComparison.Ordinal))
                throw new TimeoutException("La comprobación de la salida sigue sin respuesta.");
            return ValueTask.FromResult(result);
        }
    }
}
