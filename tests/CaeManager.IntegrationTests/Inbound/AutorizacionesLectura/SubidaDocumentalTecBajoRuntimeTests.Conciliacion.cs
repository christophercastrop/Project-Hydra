using System.Data.Common;
using CaeManager.Application.Common;
using CaeManager.Application.Inbound.ContratosAcceso.PendientesValidacion;
using CaeManager.Domain.Inbound.AutorizacionesLectura;
using CaeManager.Domain.Inbound.ConsentimientoLectura;
using CaeManager.Domain.Inbound.EvidenciasInbound;
using CaeManager.Domain.Inbound.PendientesValidacion;
using CaeManager.Infrastructure.Coordinacion;
using CaeManager.Infrastructure.Inbound.Caducidades;
using CaeManager.Infrastructure.Persistence;
using CaeManager.IntegrationTests.Tenants;
using CaeManager.Web.Features.Inbound.TenantTec.Servicios;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace CaeManager.IntegrationTests.Inbound.AutorizacionesLectura;

public partial class SubidaDocumentalTecBajoRuntimeTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task El_proceso_alimenta_el_indice_de_porteria_antes_de_abrir_la_cola_incluso_sin_senal(bool perder)
    {
        var evento = await SubirConSenalAsync(perder);
        var sur = await PrepararAsync(OtroTce, OtroTec, "Sur", "Luis");
        await SubirParaIndiceAsync(OtroTec, sur.Id);
        await ConcederIndiceAsync();
        await using var proveedor = Aplicacion(Tce, servicios =>
        {
            servicios.AddSingleton<ITenantActual>(new TenantActualDeAlta());
            servicios.AddSingleton<ICurrentUserService>(new CurrentUserServiceFalso());
            servicios.AddSingleton<IActorAuditoria>(new ActorAuditoriaFijoFalso());
        });
        var lider = new LiderDelIndice();
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Inbound:IndicePendientes:Habilitado"] = "true"
        }).Build();
        using var servicio = new CaducidadesInboundHostedService(proveedor.GetRequiredService<IServiceScopeFactory>(),
            lider, TimeProvider.System, NullLogger<CaducidadesInboundHostedService>.Instance, config);
        await servicio.StartAsync(default);
        try
        {
            await lider.Ciclo.Task.WaitAsync(TimeSpan.FromSeconds(30));
        }
        finally
        {
            await servicio.StopAsync(default);
        }

        await using var tec = Runtime(Tec);
        var original = await tec.Documentos.SingleAsync();
        await using var tce = Runtime(Tce);
        var contrato = await ContratoDeTceAsync();
        var tipo = await tce.TiposDocumento.SingleAsync(t => t.Nombre == "Formación PRL");
        var corte = DateTime.UtcNow;
        var fila = await PendientesSinVeredicto.AlCorte(tce.PendientesValidacionInbound, tce.ContratosAcceso,
            tce.EvidenciasInbound, tce.VeredictosInbound, corte).SingleAsync();
        (fila.TenantId, fila.ContratoAccesoId, fila.DocumentoOrigenId).Should().Be((Tce.Id, contrato, evento.AgregadoId));
        (fila.TrabajadorOrigenId, fila.TipoDocumentoId, fila.SubidoEnUtc).Should()
            .Be((original.TrabajadorId, (Guid?)tipo.Id, (DateTime?)original.CreadoEnUtc));
        (await tce.SenalesInbound.CountAsync(s => s.ProcesadaEnUtc != null)).Should().Be(perder ? 0 : 1);
        (await tec.AccesosLecturaInbound.CountAsync(a => a.Tipo == TipoAccesoLecturaInbound.IndicePendientes))
            .Should().Be(1);
        await using var otro = Runtime(OtroTce);
        await using var otroTec = Runtime(OtroTec);
        var originalSur = await otroTec.Documentos.SingleAsync();
        var filaSur = await otro.PendientesValidacionInbound.SingleAsync();
        (filaSur.TenantId, filaSur.ContratoAccesoId, filaSur.DocumentoOrigenId).Should()
            .Be((OtroTce.Id, sur.ContratoAccesoId, originalSur.Id));
        filaSur.TrabajadorOrigenId.Should().Be(originalSur.TrabajadorId);
        (await otroTec.AccesosLecturaInbound.SingleAsync(a => a.Tipo == TipoAccesoLecturaInbound.IndicePendientes))
            .TenantLectorId.Should().Be(OtroTce.Id);
    }

    [Fact]
    public async Task Una_senal_posterior_a_la_pasada_diaria_actualiza_porteria_ese_mismo_dia_una_sola_vez()
    {
        var fila = await PrepararAsync(Tce, Tec, "Norte", "Ana");
        await ConcederIndiceAsync();
        await using var sistema = Sistema(Tce);
        var habilitado = false;
        var proceso = new IndicePendientesInbound(sistema.GetRequiredService<IServiceScopeFactory>(),
            new RelojFijo(DateTime.UtcNow.AddMinutes(2)), NullLogger.Instance, () => habilitado);
        async Task<bool> CicloAsync()
        {
            using var actor = AmbitoActorAuditoria.EstablecerSistema();
            using var tenant = AmbitoTenantExplicito.Establecer(Tce.Id);
            return await proceso.ProcesarTenantAsync(Tce.Id, default);
        }

        (await CicloAsync()).Should().BeFalse();
        await using var tec = Runtime(Tec);
        (await tec.AccesosLecturaInbound.AnyAsync()).Should().BeFalse();
        habilitado = true;
        (await CicloAsync()).Should().BeTrue("la primera lectura está concedida pero vacía");
        await using var tce = Runtime(Tce);
        (await tce.PendientesValidacionInbound.AnyAsync()).Should().BeFalse();
        await SubirParaIndiceAsync(Tec, fila.Id);
        (await CicloAsync()).Should().BeTrue("hay señal nueva aunque ya se hizo la pasada diaria");
        (await CicloAsync()).Should().BeFalse("no debe repetir la lectura al consumir la señal");
        (await tce.PendientesValidacionInbound.SingleAsync()).DocumentoOrigenId.Should().Be((await tec.Documentos.SingleAsync()).Id);
        (await tec.AccesosLecturaInbound.CountAsync(a => a.Tipo == TipoAccesoLecturaInbound.IndicePendientes))
            .Should().Be(2);
    }

    [Fact]
    public async Task Una_pendiente_historica_sin_fecha_se_reemplaza_junto_con_el_acuse_o_se_conserva_intacta()
    {
        await SubirConSenalAsync(perder: false);
        await ConcederIndiceAsync();
        var contrato = await ContratoDeTceAsync();
        await using var tec = Runtime(Tec);
        var original = await tec.Documentos.SingleAsync();
        await using var tce = Runtime(Tce);
        var tipo = await tce.TiposDocumento.SingleAsync(t => t.Nombre == "Formación PRL");
        var historica = PendienteValidacionInbound.Indexar(
            new(contrato, original.Id), original.TrabajadorId, tipo.Id, DateTime.UtcNow);
        tce.PendientesValidacionInbound.Add(historica);
        await tce.SaveChangesAsync();

        Func<Task> intento = () => ConciliarAsync(contrato, new FalloAlGuardarIndice());
        var error = await intento.Should().ThrowAsync<Exception>();
        error.Which.GetBaseException().Message.Should().Be(FalloAlGuardarIndice.Mensaje);
        var conservada = await tce.PendientesValidacionInbound.AsNoTracking().SingleAsync();
        conservada.Id.Should().Be(historica.Id);
        conservada.EstaPendiente.Should().BeTrue();
        conservada.SubidoEnUtc.Should().BeNull();
        (await tce.SenalesInbound.AsNoTracking().SingleAsync()).EstaProcesada.Should().BeFalse();
        (await tec.AccesosLecturaInbound.SingleAsync()).Tipo.Should().Be(TipoAccesoLecturaInbound.IndicePendientes);

        await ConciliarAsync(contrato);
        await ConciliarAsync(contrato);
        var filas = await tce.PendientesValidacionInbound.AsNoTracking().ToListAsync();
        filas.Should().HaveCount(2);
        var retirada = filas.Single(p => p.Id == historica.Id);
        retirada.Estado.Should().Be(EstadoPendienteValidacionInbound.Retirado);
        retirada.SubidoEnUtc.Should().BeNull();
        var vigente = filas.Single(p => p.EstaPendiente);
        (vigente.DocumentoOrigenId, vigente.TrabajadorOrigenId, vigente.TipoDocumentoId, vigente.SubidoEnUtc).Should()
            .Be((original.Id, original.TrabajadorId, (Guid?)tipo.Id, (DateTime?)original.CreadoEnUtc));
        (await tce.SenalesInbound.AsNoTracking().SingleAsync()).EstaProcesada.Should().BeTrue();
    }

    [Fact]
    public async Task El_indice_no_duplica_la_subida_y_la_retira_si_se_revoca_el_consentimiento()
    {
        await SubirConSenalAsync(perder: false);
        await ConcederIndiceAsync();
        var contrato = await ContratoDeTceAsync();
        await ConciliarAsync(contrato);
        await ConciliarAsync(contrato);
        await using var tce = Runtime(Tce);
        var pendiente = await tce.PendientesValidacionInbound.AsNoTracking().SingleAsync();
        pendiente.EstaPendiente.Should().BeTrue();

        await using var tec = Runtime(Tec);
        tec.RevocacionesLecturaTenantTce.Add(RevocacionLecturaTenantTce.Revocar(Tce.Id, Tec.Usuario, DateTime.UtcNow));
        await tec.SaveChangesAsync();
        await ConciliarAsync(contrato);
        var retirada = await tce.PendientesValidacionInbound.AsNoTracking().SingleAsync();
        retirada.Id.Should().Be(pendiente.Id);
        retirada.Estado.Should().Be(EstadoPendienteValidacionInbound.Retirado);
        (await tec.AccesosLecturaInbound.CountAsync(a => a.Tipo == TipoAccesoLecturaInbound.IndicePendientes))
            .Should().Be(2, "la revocación no concede otra lectura");
    }

    [Fact]
    public async Task El_indice_cierra_la_subida_con_evidencia_firme_y_no_la_reabre()
    {
        await SubirConSenalAsync(perder: false);
        await ConcederIndiceAsync();
        var contrato = await ContratoDeTceAsync();
        await ConciliarAsync(contrato);
        await using var tce = Runtime(Tce);
        var entrada = await tce.PendientesValidacionInbound.AsNoTracking().SingleAsync();
        tce.EvidenciasInbound.Add(EvidenciaInbound.Registrar(
            new(contrato, Tec.Id, entrada.DocumentoOrigenId, Guid.NewGuid()), entrada.TipoDocumentoId!.Value,
            new(entrada.TrabajadorOrigenId, "Ana Norte", "12345678Z"), Hoy.AddDays(-1), Hoy.AddDays(10), false, null,
            new($"{Tce.Id:N}/evidencias/{Guid.NewGuid():N}.pdf", new string('b', 64)), Tce.Usuario, DateTime.UtcNow,
            entrada.SubidoEnUtc));
        await tce.SaveChangesAsync();
        await ConciliarAsync(contrato);
        await ConciliarAsync(contrato);
        (await tce.PendientesValidacionInbound.AsNoTracking().SingleAsync()).Estado
            .Should().Be(EstadoPendienteValidacionInbound.ConVeredicto);
    }

    [Fact]
    public async Task La_senal_recuperada_durante_la_lectura_queda_para_la_siguiente_pasada()
    {
        await SubirConSenalAsync(perder: true);
        await ConcederIndiceAsync();
        var contrato = await ContratoDeTceAsync();
        await ConciliarAsync(contrato, new AntesDeLeerIndice(() => DespacharAsync()));
        await using var tce = Runtime(Tce);
        (await tce.SenalesInbound.AsNoTracking().SingleAsync()).EstaProcesada.Should().BeFalse();
        await ConciliarAsync(contrato);
        (await tce.SenalesInbound.AsNoTracking().SingleAsync()).EstaProcesada.Should().BeTrue();
        (await tce.PendientesValidacionInbound.CountAsync()).Should().Be(1);
    }

    [Fact]
    public async Task Un_fallo_al_guardar_el_indice_conserva_la_traza_pero_no_la_entrada_ni_el_acuse()
    {
        await SubirConSenalAsync(perder: false);
        await ConcederIndiceAsync();
        var contrato = await ContratoDeTceAsync();
        var fallo = new FalloAlGuardarIndice();
        Func<Task> intento = () => ConciliarAsync(contrato, fallo);
        var error = await intento.Should().ThrowAsync<Exception>();
        error.Which.GetBaseException().Message.Should().Be(FalloAlGuardarIndice.Mensaje);

        await using var tce = Runtime(Tce);
        (await tce.PendientesValidacionInbound.AnyAsync()).Should().BeFalse();
        (await tce.SenalesInbound.AsNoTracking().SingleAsync()).EstaProcesada.Should().BeFalse();
        await using var tec = Runtime(Tec);
        (await tec.AccesosLecturaInbound.SingleAsync()).Tipo.Should().Be(TipoAccesoLecturaInbound.IndicePendientes);
        await ConciliarAsync(contrato);
        (await tce.SenalesInbound.SingleAsync()).EstaProcesada.Should().BeTrue();
        (await tce.PendientesValidacionInbound.CountAsync()).Should().Be(1);
    }

    [Fact]
    public async Task El_error_del_lector_no_retira_ni_confirma_y_el_reintento_conserva_la_fecha_original()
    {
        await SubirConSenalAsync(perder: true);
        await ConcederIndiceAsync();
        var contrato = await ContratoDeTceAsync();
        await ConciliarAsync(contrato);
        await DespacharAsync();
        await using var tce = Runtime(Tce);
        var antes = await tce.PendientesValidacionInbound.AsNoTracking().SingleAsync();
        var fallo = new AntesDeLeerIndice(() => throw new InvalidOperationException("lectura interrumpida"));
        Func<Task> intento = () => ConciliarAsync(contrato, fallo);
        await intento.Should().ThrowAsync<InvalidOperationException>().WithMessage("lectura interrumpida");
        (await tce.SenalesInbound.AsNoTracking().SingleAsync()).EstaProcesada.Should().BeFalse();
        (await tce.PendientesValidacionInbound.AsNoTracking().SingleAsync()).EstaPendiente.Should().BeTrue();
        await ConciliarAsync(contrato);
        var tras = await tce.PendientesValidacionInbound.AsNoTracking().SingleAsync();
        (tras.Id, tras.IndexadoEnUtc, tras.SubidoEnUtc).Should().Be((antes.Id, antes.IndexadoEnUtc, antes.SubidoEnUtc));
    }

    private async Task SubirParaIndiceAsync(Sesion sesion, Guid requerimiento)
    {
        await using var proveedor = Aplicacion(sesion);
        using var tenant = AmbitoTenantExplicito.Establecer(sesion.Id);
        await using var ambito = proveedor.CreateAsyncScope();
        var resultado = await SubirAsync(ambito.ServiceProvider, requerimiento);
        resultado.Resultado.Should().Be(ResultadoSubidaTec.Subido, resultado.Mensaje);
    }

    private async Task ConciliarAsync(Guid contrato, DbCommandInterceptor? interceptor = null)
    {
        using var actor = AmbitoActorAuditoria.EstablecerSistema();
        using var tenant = AmbitoTenantExplicito.Establecer(Tce.Id);
        await using var sistema = Sistema(Tce, fallo: interceptor);
        await using var ambito = sistema.CreateAsyncScope();
        var db = ambito.ServiceProvider.GetRequiredService<CaeManagerDbContext>();
        await IndicePendientesInbound.ConciliarContratoAsync(db, contrato, TimeProvider.System, default);
    }

    private sealed class AntesDeLeerIndice(Func<Task> accion) : DbCommandInterceptor
    {
        public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains("app_inbound_documentos_para_indice", StringComparison.Ordinal))
                await accion();
            return result;
        }
    }

    private sealed class FalloAlGuardarIndice : DbCommandInterceptor
    {
        internal const string Mensaje = "Fallo tras escribir el índice y antes del commit.";

        public override async ValueTask<DbDataReader> ReaderExecutedAsync(
            DbCommand command, CommandExecutedEventData eventData, DbDataReader result,
            CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains("INSERT INTO \"PendientesValidacionInbound\"", StringComparison.Ordinal))
            {
                await result.DisposeAsync();
                throw new InvalidOperationException(Mensaje);
            }
            return result;
        }
    }

    private sealed class LiderDelIndice : IEleccionLiderService
    {
        public TaskCompletionSource Ciclo { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<bool> IntentarEjecutarComoLiderAsync(
            string clave, Func<CancellationToken, Task> trabajo, CancellationToken cancellationToken)
        {
            if (clave != "indice-pendientes-inbound" || Ciclo.Task.IsCompleted)
                return false;
            try
            {
                await trabajo(cancellationToken);
                Ciclo.TrySetResult();
                return true;
            }
            catch (Exception ex)
            {
                Ciclo.TrySetException(ex);
                throw;
            }
        }
    }
}
