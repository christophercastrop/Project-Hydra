using CaeManager.Application.Centros;
using CaeManager.Application.Common;
using CaeManager.Application.Visitas.Antelacion;
using CaeManager.Application.Visitas.Commands.CancelarVisita;
using CaeManager.Application.Visitas.Commands.ReactivarVisita;
using CaeManager.Domain.Auditoria;
using CaeManager.Domain.Centros;
using CaeManager.Domain.Common;
using CaeManager.Domain.Configuracion;
using CaeManager.Domain.Empresas;
using CaeManager.Domain.Trabajadores;
using CaeManager.Domain.Visitas;
using CaeManager.Infrastructure.Auditing;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using CaeManager.Infrastructure.Persistence.Interceptors;
using CaeManager.Infrastructure.Persistence.Repositories;
using FluentAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace CaeManager.IntegrationTests.Visitas;

/// <summary>
/// Reactivar una Visita comprueba la versión que el usuario vio (contrato de la ficha 09, el mismo de
/// «Deshacer» la anotación de vigencia) y es idempotente. Con Postgres real, los interceptores de producción
/// (incluido <see cref="ConcurrenciaOptimistaInterceptor"/>, sin el cual la versión no cambia nunca y el test
/// no prueba nada) y DOS contextos que hacen de dos circuitos de Blazor: el circuito A cancela y conserva la
/// Visita rastreada; el circuito B actúa después. Sin releer de la base de datos, A compararía contra su copia
/// vieja, pasaría la versión y chocaría en el UPDATE.
/// </summary>
public class ReactivarVisitaConcurrenciaTests : IAsyncLifetime
{
    private readonly string _cadenaConexion = BaseDatosPostgresDePruebas.CadenaConexionUnica();
    private readonly Guid _tenant = Guid.NewGuid();

    public async Task InitializeAsync()
    {
        await using var contexto = CrearContexto();
        await contexto.Database.MigrateAsync();
    }

    public Task DisposeAsync() => BaseDatosPostgresDePruebas.EliminarAsync(_cadenaConexion);

    [Fact]
    public async Task Reactivar_con_la_version_vigente_reactiva_y_renueva_la_version()
    {
        var visitaId = await SembrarVisitaAsync();
        await using var circuitoA = CrearContexto();
        var recibo = (await CancelarAsync(circuitoA, visitaId, "Obra aplazada")).Valor;

        var resultado = await ReactivarAsync(circuitoA, visitaId, recibo.VersionResultante, "Se retoma");

        resultado.EsExitoso.Should().BeTrue(resultado.EsFallido ? resultado.Error.Codigo : "");
        var (cancelada, _, version) = await LeerAsync(visitaId);
        cancelada.Should().BeFalse();
        version.Should().NotBe(recibo.VersionResultante, "control: el interceptor de concurrencia estaba registrado y la versión se renovó");
    }

    [Fact]
    public async Task Deshacer_tras_un_cambio_ajeno_en_otro_circuito_da_conflicto_y_no_pisa_la_nueva_cancelacion()
    {
        var visitaId = await SembrarVisitaAsync();
        await using var circuitoA = CrearContexto();
        var recibo = (await CancelarAsync(circuitoA, visitaId, "Primer motivo")).Valor;

        // Otra persona la reactiva y la vuelve a cancelar, con otro motivo.
        await using (var circuitoB = CrearContexto())
        {
            var actual = (await LeerAsync(visitaId)).Version;
            (await ReactivarAsync(circuitoB, visitaId, actual, null)).EsExitoso.Should().BeTrue("control positivo");
            (await CancelarAsync(circuitoB, visitaId, "Segundo motivo")).EsExitoso.Should().BeTrue("control positivo");
        }

        var deshacer = await ReactivarAsync(circuitoA, visitaId, recibo.VersionResultante);

        deshacer.EsFallido.Should().BeTrue();
        deshacer.Error.Codigo.Should().Be(ConcurrenciaOptimista.CodigoConflicto,
            "el conflicto sale del handler, no de una DbUpdateConcurrencyException");
        deshacer.Error.Mensaje.Should().Contain("cambió").And.Contain("recargado");
        var (cancelada, motivo, _) = await LeerAsync(visitaId);
        cancelada.Should().BeTrue("el cambio ajeno sigue en pie");
        motivo.Should().Be("Segundo motivo");
    }

    [Fact]
    public async Task Un_segundo_deshacer_sobre_una_visita_ya_reactivada_es_exito_sin_escribir_ni_auditar_otra_vez()
    {
        var visitaId = await SembrarVisitaAsync();
        await using var circuitoA = CrearContexto();
        var recibo = (await CancelarAsync(circuitoA, visitaId, "Obra aplazada")).Valor;

        await using (var circuitoB = CrearContexto())
            (await ReactivarAsync(circuitoB, visitaId, recibo.VersionResultante, "Motivo de B")).EsExitoso.Should().BeTrue("control positivo");
        var antes = await LeerAsync(visitaId);
        var filasAntes = await ContarAuditoriaAsync(visitaId);

        var segundo = await ReactivarAsync(circuitoA, visitaId, recibo.VersionResultante, "Motivo de A");

        segundo.EsExitoso.Should().BeTrue(segundo.EsFallido ? segundo.Error.Codigo : "");
        var despues = await LeerAsync(visitaId);
        despues.Should().Be(antes, "no se escribió nada: ni la versión ni la reactivación de B");
        (await ContarAuditoriaAsync(visitaId)).Should().Be(filasAntes);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Otra_escritura_del_circuito_no_guarda_el_sello_cancelado_ni_pierde_el_anterior(bool reactivar)
    {
        var id = await SembrarVisitaAsync();
        await using var contexto = CrearContexto();
        var visita = await contexto.Visitas.SingleAsync(v => v.Id == id);
        var centro = await contexto.Centros.SingleAsync(c => c.Id == visita.CentroId);
        centro.EstablecerGestionCae(ModalidadGestionCae.SinGestionCae);
        var anterior = new Visita(centro.Id, visita.FechaInicio, visita.FechaFin, null);
        contexto.Visitas.Add(anterior);
        var trabajador = Trabajador.DeEmpresa(centro.EmpresaId, "Ana", "García", "77189989B");
        contexto.Trabajadores.Add(trabajador);
        contexto.ParametrosSistema.Add(new ParametroSistema(30, 15));
        foreach (var pendiente in new[] { anterior, visita })
        {
            pendiente.RegistrarOrigenSolicitud(Guid.NewGuid(), DateTime.UtcNow.AddHours(-1));
            contexto.VisitasTrabajadores.Add(new VisitaTrabajador(pendiente.Id, trabajador.Id));
        }
        await contexto.SaveChangesAsync();
        var evaluador = new EvaluadorExpedienteVisitaService(contexto, contexto, contexto, contexto,
            new EvaluacionDeAccesoPorCentroService(contexto, contexto, contexto, contexto, contexto, new AlcanceDatosServiceFalso()),
            contexto, new VisitaRepository(contexto), contexto, NullLogger<EvaluadorExpedienteVisitaService>.Instance);
        (await evaluador.EvaluarActualizadaAsync(anterior.Id)).Should().BeTrue();

        var version = reactivar ? (await CancelarAsync(contexto, id, "Aplazada")).Valor.VersionResultante : Guid.Empty;
        var intentos = 0;
        var intentoDeSello = false;
        void Cancelar(object? remitente, SavingChangesEventArgs args)
        {
            if (++intentos == 1 && reactivar) return;
            intentoDeSello = visita.FechaHoraExpedienteCompletoUtc is not null;
            throw new OperationCanceledException();
        }
        contexto.SavingChanges += Cancelar;
        if (reactivar)
        {
            var handler = new ReactivarVisitaCommandHandler(new VisitaRepository(contexto), contexto,
                new AlcanceDatosServiceFalso(), evaluador, NullLogger<ReactivarVisitaCommandHandler>.Instance);
            (await handler.Handle(new ReactivarVisitaCommand(id, version), CancellationToken.None)).EsExitoso.Should().BeTrue();
            intentos.Should().Be(2);
        }
        else
            await Assert.ThrowsAsync<OperationCanceledException>(() => evaluador.EvaluarActualizadaAsync(id));
        contexto.SavingChanges -= Cancelar;
        intentoDeSello.Should().BeTrue();
        visita.FechaHoraExpedienteCompletoUtc.Should().BeNull();
        var otra = new Visita(centro.Id, visita.FechaInicio, visita.FechaFin, null);
        contexto.Visitas.Add(otra);
        await contexto.SaveChangesAsync();

        await using var lectura = CrearContexto();
        (await lectura.Visitas.AnyAsync(v => v.Id == otra.Id)).Should().BeTrue();
        (await lectura.Visitas.SingleAsync(v => v.Id == anterior.Id)).FechaHoraExpedienteCompletoUtc.Should().NotBeNull();
        var guardada = await lectura.Visitas.SingleAsync(v => v.Id == id);
        guardada.EstaCancelada.Should().BeFalse();
        guardada.FechaHoraExpedienteCompletoUtc.Should().BeNull();
    }

    // ── Composición ───────────────────────────────────────────────────────

    private static Task<Result<VisitaCanceladaDto>> CancelarAsync(CaeManagerDbContext contexto, Guid visitaId, string motivo) =>
        new CancelarVisitaCommandHandler(new VisitaRepository(contexto), contexto, new AlcanceDatosServiceFalso())
            .Handle(new CancelarVisitaCommand(visitaId, motivo), CancellationToken.None);

    private static Task<Result> ReactivarAsync(CaeManagerDbContext contexto, Guid visitaId, Guid version, string? motivo = null) =>
        new ReactivarVisitaCommandHandler(
                new VisitaRepository(contexto), contexto, new AlcanceDatosServiceFalso(), new EvaluadorExpedienteNulo(),
                NullLogger<ReactivarVisitaCommandHandler>.Instance)
            .Handle(new ReactivarVisitaCommand(visitaId, version, motivo), CancellationToken.None);

    private async Task<(bool Cancelada, string? Motivo, Guid Version)> LeerAsync(Guid visitaId)
    {
        await using var lectura = CrearContexto();
        var v = await lectura.Visitas.IgnoreQueryFilters().AsNoTracking().SingleAsync(x => x.Id == visitaId);
        return (v.EstaCancelada, v.MotivoCancelacion, v.Version);
    }

    private async Task<int> ContarAuditoriaAsync(Guid visitaId)
    {
        await using var lectura = CrearContexto();
        return await lectura.RegistrosAuditoria.CountAsync(r => r.EntidadTipo == nameof(Visita) && r.EntidadId == visitaId);
    }

    private async Task<Guid> SembrarVisitaAsync()
    {
        await using var contexto = CrearContexto();
        var titular = Empresa.CrearComoCliente("Titular concurrente", "B12345674", esCritico: false, notas: null, ejecutivoUsuarioId: null);
        var proveedora = new Empresa("Contratista concurrente", "B10380202");
        var centro = new Centro(titular.Id, proveedora.Id, "Almacén Norte");
        var hoy = DiaDeNegocio.Hoy();
        var visita = new Visita(centro.Id, hoy.AddDays(2), hoy.AddDays(3), null);
        contexto.Empresas.AddRange(titular, proveedora);
        contexto.Centros.Add(centro);
        contexto.Visitas.Add(visita);
        await contexto.SaveChangesAsync();
        return visita.Id;
    }

    private CaeManagerDbContext CrearContexto()
    {
        var tenantActual = new TenantActualAmbiental { TenantId = _tenant };
        var actor = new ActorAuditoriaFalso(ActorAuditoria.Normal(Guid.NewGuid()));
        var options = new DbContextOptionsBuilder<CaeManagerDbContext>()
            .UseNpgsql(_cadenaConexion, npgsql => npgsql.MigrationsAssembly("CaeManager.Migrations.PostgreSQL"))
            .AddInterceptors(new AuditoriaInterceptor(actor), new TenantSelladoInterceptor(tenantActual), new ConcurrenciaOptimistaInterceptor())
            .Options;

        return new CaeManagerDbContext(options, new EphemeralDataProtectionProvider(), tenantActual);
    }

    private sealed class ActorAuditoriaFalso(ActorAuditoria actor) : IActorAuditoria
    {
        public Task<ActorAuditoria> ObtenerAsync() => Task.FromResult(actor);

        public ActorAuditoria? ObtenerSiYaEstaResuelto() => actor;
    }

    private sealed class EvaluadorExpedienteNulo : CaeManager.Application.Visitas.Antelacion.IEvaluadorExpedienteVisitaService
    {
        public Task<bool> EvaluarAsync(Guid visitaId, CancellationToken cancellationToken = default) => Task.FromResult(false);

        public Task EvaluarPorDocumentoAsync(Guid documentoId, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }
}
