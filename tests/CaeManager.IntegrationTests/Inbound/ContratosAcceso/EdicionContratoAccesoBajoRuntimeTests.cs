using CaeManager.Application.Common;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.ContratosAcceso;
using CaeManager.Application.Inbound.ContratosAcceso.Commands.CambiarSuspensionContratoAcceso;
using CaeManager.Application.Inbound.ContratosAcceso.Commands.FijarCondicionesContratoAcceso;
using CaeManager.Application.Inbound.ContratosAcceso.Commands.RenovarContratoAcceso;
using CaeManager.Application.Plataforma;
using CaeManager.Domain.Auditoria;
using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.ContratosAcceso;
using CaeManager.Infrastructure.Autorizacion;
using CaeManager.Infrastructure.Identity;
using CaeManager.Infrastructure.Inbound.Persistence;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using CaeManager.Infrastructure.Persistence.Repositories;
using CaeManager.IntegrationTests.Operaciones;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Xunit;

namespace CaeManager.IntegrationTests.Inbound.ContratosAcceso;

public partial class ContratosAccesoBajoRuntimeTests
{
    [Fact]
    public async Task SuspensionContrato_corta_la_vigencia_y_exige_releer_para_reanudar_con_auditoria()
    {
        var actor = new ActorSuspension(ActorAuditoria.Normal(_administrador));
        await using var primero = Contexto(_propietario.Id, _administrador, actorAuditoria: actor);
        await using var segundo = Contexto(_propietario.Id, _administrador, actorAuditoria: actor);
        var hoy = DiaDeNegocio.Hoy();
        var inicial = await segundo.ContratosAcceso.SingleAsync(c => c.Id == _contratoVigente);
        var version = inicial.Version;
        (await Cambiar(primero, AccionSuspensionContrato.Suspender, version)).EsExitoso.Should().BeTrue();
        var corte = await primero.VigenciasCumplimientoInbound.Where(v => v.ContratoAccesoId == _contratoVigente)
            .OrderByDescending(v => v.Revision).FirstAsync();
        corte.Cubre(hoy).Should().BeFalse();
        (await Vigente()).Should().BeFalse();
        (await Cambiar(segundo, AccionSuspensionContrato.Reanudar, version)).Error.Codigo.Should().Be(ConcurrenciaOptimista.CodigoConflicto);
        (await Vigente()).Should().BeFalse();
        var suspendido = await segundo.ContratosAcceso.AsNoTracking().SingleAsync(c => c.Id == _contratoVigente);
        (await Cambiar(segundo, AccionSuspensionContrato.Reanudar, suspendido.Version)).EsExitoso.Should().BeTrue();
        (await Vigente()).Should().BeTrue();

        await using var lectura = Contexto(_propietario.Id);
        var registro = await lectura.RegistrosAuditoria.Where(r => r.EntidadTipo == nameof(ContratoAcceso)
            && r.EntidadId == _contratoVigente).ToListAsync();
        registro.Select(r => r.Accion).Should().BeEquivalentTo([RegistroAuditoria.AccionSuspendido, RegistroAuditoria.AccionReanudado]);
        registro.Should().OnlyContain(r => r.ActorRealUsuarioId == _administrador && r.UsuarioId == _administrador
            && r.DatosAntes != null && r.DatosDespues != null && r.DatosAntes != r.DatosDespues);

        Task<bool> Vigente() => primero.ContratosAcceso.AsNoTracking().Where(ContratoAcceso.EstaVigenteEn(hoy))
            .AnyAsync(c => c.Id == _contratoVigente);

    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SuspensionContrato_se_ordena_con_entradas_y_bajas_del_centro(bool baja)
    {
        await using var gestion = Contexto(_propietario.Id, _administrador);
        await using var otra = Contexto(_propietario.Id, _administrador);
        var contrato = await gestion.ContratosAcceso.SingleAsync(c => c.Id == _contratoVigente);
        if (baja)
        {
            contrato.Suspender();
            await gestion.SaveChangesAsync();
        }

        await using var tx = await gestion.Database.BeginTransactionAsync();
        if (baja)
        {
            var centro = await gestion.Centros.SingleAsync(c => c.Id == contrato.CentroId);
            centro.MarcarComoEliminado(_administrador);
            await new CentroRepository(gestion).GuardarBajasAsync([centro.Id], ct => gestion.SaveChangesAsync(ct), default);
        }
        else
            await new RegistroAccesoRepository(gestion).BloquearVigenciaDelCentroAsync(contrato.CentroId);

        var pid = ((NpgsqlConnection)gestion.Database.GetDbConnection()).ProcessID;
        using var plazo = new CancellationTokenSource(TimeSpan.FromMinutes(1));
        var cambio = Cambiar(otra, baja ? AccionSuspensionContrato.Reanudar : AccionSuspensionContrato.Suspender,
            contrato.Version, plazo.Token);
        Result resultado;
        try
        {
            await EsperaDeBloqueoEnPostgres.BloqueadaPorAsync(_cadena, pid, cambio, "la transición espera al Centro");
        }
        finally
        {
            await tx.CommitAsync();
            resultado = await cambio;
        }

        if (baja)
            resultado.Error.Should().Be(ContratoAccesoErrores.NoEncontrado);
        else
            resultado.EsExitoso.Should().BeTrue();
        (await gestion.ContratosAcceso.AsNoTracking().SingleAsync(c => c.Id == _contratoVigente))
            .Estado.Should().Be(EstadoContratoAcceso.Suspendido);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Editar_fin_o_cupos_espera_al_Centro_y_respeta_la_baja(bool cambiaFin)
    {
        await using var gestion = Contexto(_propietario.Id, _administrador);
        await using var otra = Contexto(_propietario.Id, _administrador);
        var contrato = await gestion.ContratosAcceso.SingleAsync(c => c.Id == _contratoVigente);
        await using var tx = await gestion.Database.BeginTransactionAsync();
        var centro = await gestion.Centros.SingleAsync(c => c.Id == contrato.CentroId);
        centro.MarcarComoEliminado(_administrador);
        await new CentroRepository(gestion).GuardarBajasAsync([centro.Id], ct => gestion.SaveChangesAsync(ct), default);
        var pid = ((NpgsqlConnection)gestion.Database.GetDbConnection()).ProcessID;
        using var plazo = new CancellationTokenSource(TimeSpan.FromMinutes(1));
        var usuario = new CurrentUserServiceFalso(_administrador, Roles.Administrador, _propietario.Id, papel: PapelActivo.TenantDeOrigen);
        var tenant = new TenantActualAmbiental { TenantId = _propietario.Id };
        var alcance = new AlcanceDatosService(otra, usuario, tenant, new SesionPrivilegiadaAusente());
        var cambio = cambiaFin
            ? CambiarFinAsync(otra, false, DiaDeNegocio.Hoy().AddDays(40), contrato.Version, plazo.Token)
            : new FijarCondicionesContratoAccesoCommandHandler(new ContratoAccesoRepository(otra), alcance, otra,
                new AutorizacionInbound(usuario), new TransaccionDeComando(otra), alcance, otra, tenant, usuario, TimeProvider.System)
                .Handle(new(_contratoVigente, new(CupoTrabajadores: 5, MotivoCupo: "Aforo"), contrato.Version), plazo.Token);
        Result resultado;
        try
        {
            await EsperaDeBloqueoEnPostgres.BloqueadaPorAsync(_cadena, pid, cambio, "la edición espera al Centro");
        }
        finally
        {
            await tx.CommitAsync();
            resultado = await cambio;
        }
        resultado.Error.Should().Be(ContratoAccesoErrores.NoEncontrado);
        var actual = await gestion.ContratosAcceso.AsNoTracking().SingleAsync(c => c.Id == contrato.Id);
        actual.Version.Should().Be(contrato.Version);
        actual.FechaFin.Should().Be(contrato.FechaFin);
        actual.CupoTrabajadores.Should().Be(contrato.CupoTrabajadores);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Renovar_un_contrato_suspendido_espera_al_Centro_y_respeta_la_baja(bool baja)
    {
        await using var gestion = Contexto(_propietario.Id, _administrador);
        await using var otra = Contexto(_propietario.Id, _administrador);
        var contrato = await gestion.ContratosAcceso.SingleAsync(c => c.Id == _contratoVigente);
        contrato.Suspender();
        await gestion.SaveChangesAsync();
        var fin = DiaDeNegocio.Hoy().AddDays(40);
        await using var tx = await gestion.Database.BeginTransactionAsync();
        if (baja)
        {
            var centro = await gestion.Centros.SingleAsync(c => c.Id == contrato.CentroId);
            centro.MarcarComoEliminado(_administrador);
            await new CentroRepository(gestion).GuardarBajasAsync([centro.Id], ct => gestion.SaveChangesAsync(ct), default);
        }
        else
            await new RegistroAccesoRepository(gestion).BloquearVigenciaDelCentroAsync(contrato.CentroId);

        var pid = ((NpgsqlConnection)gestion.Database.GetDbConnection()).ProcessID;
        using var plazo = new CancellationTokenSource(TimeSpan.FromMinutes(1));
        var cambio = CambiarFinAsync(otra, true, fin, contrato.Version, plazo.Token);
        Result resultado;
        try
        {
            await EsperaDeBloqueoEnPostgres.BloqueadaPorAsync(_cadena, pid, cambio, "la renovación espera al Centro");
        }
        finally
        {
            await tx.CommitAsync();
            resultado = await cambio;
        }

        if (baja)
            resultado.Error.Should().Be(ContratoAccesoErrores.NoEncontrado);
        else
            resultado.EsExitoso.Should().BeTrue();
        var actual = await gestion.ContratosAcceso.AsNoTracking().SingleAsync(c => c.Id == contrato.Id);
        actual.Estado.Should().Be(EstadoContratoAcceso.Suspendido);
        actual.FechaFin.Should().Be(baja ? contrato.FechaFin : fin);
    }

    private Task<Result> Cambiar(CaeManagerDbContext db, AccionSuspensionContrato accion, Guid vista, CancellationToken ct = default)
    {
        var usuario = new CurrentUserServiceFalso(_administrador, Roles.Administrador, _propietario.Id, papel: PapelActivo.TenantDeOrigen);
        var tenant = new TenantActualAmbiental { TenantId = _propietario.Id };
        var alcance = new AlcanceDatosService(db, usuario, tenant, new SesionPrivilegiadaAusente());
        return new CambiarSuspensionContratoAccesoCommandHandler(new ContratoAccesoRepository(db), db, alcance, db,
            usuario, new AutorizacionInbound(usuario), alcance, new TransaccionDeComando(db), db, db, TimeProvider.System)
            .Handle(new(_contratoVigente, accion, vista), ct);
    }

    private sealed class ActorSuspension(ActorAuditoria actor) : IActorAuditoria
    {
        public Task<ActorAuditoria> ObtenerAsync() => Task.FromResult(actor);
        public ActorAuditoria? ObtenerSiYaEstaResuelto() => actor;
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Renovar_y_fijar_condiciones_con_la_misma_version_no_pisan_cambios(bool renovarPrimero)
    {
        await using var primero = Contexto(_propietario.Id, _administrador);
        await using var segundo = Contexto(_propietario.Id, _administrador);
        // Las lecturas de pantalla no deben dejar la versión antigua en el rastreador del segundo comando.
        var inicial = await LeerAsync(primero);
        var otraLectura = await LeerAsync(segundo);
        inicial.Version.Should().NotBeEmpty().And.Be(otraLectura.Version);
        var nuevoFin = DiaDeNegocio.Hoy().AddDays(40);

        (await EditarAsync(primero, renovarPrimero, inicial.Version)).EsExitoso.Should().BeTrue();
        var confirmado = await LeerAsync(primero);
        confirmado.Version.Should().NotBe(inicial.Version);
        var obsoleto = await EditarAsync(segundo, !renovarPrimero, otraLectura.Version);
        obsoleto.EsExitoso.Should().BeFalse();
        obsoleto.Error.Codigo.Should().Be(ConcurrenciaOptimista.CodigoConflicto);

        await using var lectura = Contexto(_propietario.Id, _administrador);
        var final = await LeerAsync(lectura);
        final.Version.Should().Be(confirmado.Version);
        final.FechaFin.Should().Be(renovarPrimero ? nuevoFin : inicial.FechaFin);
        final.Tipo.Should().Be(renovarPrimero ? inicial.Tipo : TipoContratoAcceso.Obra);
        var historial = await lectura.HistorialVigenciaContratos.Where(h => h.ContratoAccesoId == _contratoVigente).ToListAsync();
        if (renovarPrimero)
        {
            var cambio = historial.Should().ContainSingle().Which;
            cambio.Origen.Should().Be(OrigenCambioVigencia.Renovacion);
            cambio.FechaFinAnterior.Should().Be(inicial.FechaFin);
            cambio.FechaFinNueva.Should().Be(nuevoFin);
        }
        else
            historial.Should().BeEmpty();

        Task<ContratoAcceso> LeerAsync(CaeManagerDbContext db) =>
            db.ContratosAcceso.AsNoTracking().SingleAsync(c => c.Id == _contratoVigente);

        Task<Result> EditarAsync(CaeManagerDbContext db, bool renovar, Guid version)
        {
            var usuario = new CurrentUserServiceFalso(_administrador, Roles.Administrador, _propietario.Id, papel: PapelActivo.TenantDeOrigen);
            var tenant = new TenantActualAmbiental { TenantId = _propietario.Id };
            var alcance = new AlcanceDatosService(db, usuario, tenant, new SesionPrivilegiadaAusente());
            var autorizacion = new AutorizacionInbound(usuario);
            var repositorio = new ContratoAccesoRepository(db);
            return renovar
                ? new RenovarContratoAccesoCommandHandler(repositorio, alcance, db, usuario, TimeProvider.System, autorizacion,
                    db, tenant, new TransaccionDeComando(db), alcance)
                    .Handle(new(_contratoVigente, nuevoFin, version), CancellationToken.None)
                : new FijarCondicionesContratoAccesoCommandHandler(repositorio, alcance, db, autorizacion,
                    new TransaccionDeComando(db), alcance, db, tenant, usuario, TimeProvider.System)
                    .Handle(new(_contratoVigente, new(Tipo: TipoContratoAcceso.Obra), version), CancellationToken.None);
        }
    }
}
