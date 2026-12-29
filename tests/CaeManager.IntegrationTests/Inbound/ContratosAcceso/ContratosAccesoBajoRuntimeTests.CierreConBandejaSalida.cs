using CaeManager.Application.Common;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.ContratosAcceso.Commands.CerrarContratoAcceso;
using CaeManager.Application.Inbound.ContratosAcceso.Eventos;
using CaeManager.Application.Plataforma;
using CaeManager.Domain.BandejaSalida;
using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.ContratosAcceso;
using CaeManager.Infrastructure.Autorizacion;
using CaeManager.Infrastructure.BandejaSalida;
using CaeManager.Infrastructure.Identity;
using CaeManager.Infrastructure.Inbound.Persistence;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using CaeManager.IntegrationTests.Operaciones;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Npgsql;
using Xunit;

namespace CaeManager.IntegrationTests.Inbound.ContratosAcceso;

public partial class ContratosAccesoBajoRuntimeTests
{
    [Theory]
    [InlineData(EstadoContratoAcceso.Activo, EstadoContratoAcceso.Finalizado)]
    [InlineData(EstadoContratoAcceso.Suspendido, EstadoContratoAcceso.Suspendido)]
    public async Task Cerrar_un_contrato_ya_empezado_guarda_el_cierre_y_un_solo_evento_aunque_se_reintente(
        EstadoContratoAcceso estadoInicial, EstadoContratoAcceso estadoGuardado)
    {
        var fechaCierre = DiaDeNegocio.Hoy();
        await using (var escritura = Contexto(_propietario.Id, _administrador))
        {
            var contrato = await escritura.ContratosAcceso.SingleAsync(c => c.Id == _contratoVigente);
            if (estadoInicial == EstadoContratoAcceso.Suspendido)
            {
                contrato.Suspender();
                await escritura.SaveChangesAsync();
            }

            contrato.EstadoEfectivo.Should().Be(estadoInicial);

            var resultado = await CerrarAsync(escritura, _propietario.Id, _administrador,
                new CerrarContratoAccesoCommand(contrato.Id, fechaCierre, contrato.Version));
            resultado.EsExitoso.Should().BeTrue();
        }

        Guid eventoId;
        await using (var segundoCierre = Contexto(_propietario.Id, _administrador))
        {
            var contrato = await segundoCierre.ContratosAcceso.AsNoTracking().SingleAsync(c => c.Id == _contratoVigente);
            contrato.Estado.Should().Be(estadoGuardado);
            contrato.EstadoEfectivo.Should().Be(EstadoContratoAcceso.Finalizado);
            contrato.FechaCierreReal.Should().Be(fechaCierre);

            var evento = await segundoCierre.EventosBandejaSalida.IgnoreQueryFilters()
                .Where(e => e.Tipo == ContratoAccesoFinalizado.TipoEstable).AsNoTracking().SingleAsync();
            evento.TenantId.Should().Be(_propietario.Id);
            evento.Tipo.Should().Be(ContratoAccesoFinalizado.TipoEstable);
            evento.AgregadoId.Should().Be(contrato.Id);
            evento.ClaveIdempotencia.Should().Be(contrato.Id.ToString("D"));
            eventoId = evento.Id;

            var repetido = await CerrarAsync(segundoCierre, _propietario.Id, _administrador,
                new CerrarContratoAccesoCommand(contrato.Id, fechaCierre.AddDays(-1), contrato.Version));
            repetido.EsExitoso.Should().BeFalse();
            repetido.Error.Codigo.Should().Be("ContratoAcceso.YaCerrado");
        }

        await using var lectura = Contexto(_propietario.Id, _administrador);
        (await lectura.ContratosAcceso.SingleAsync(c => c.Id == _contratoVigente)).FechaCierreReal.Should().Be(fechaCierre);
        (await lectura.EventosBandejaSalida.IgnoreQueryFilters()
            .Where(e => e.Tipo == ContratoAccesoFinalizado.TipoEstable).SingleAsync()).Id.Should().Be(eventoId);
    }

    [Fact]
    public async Task Cerrar_espera_a_porteria_y_relee_la_version_sin_emitir_un_fin_obsoleto()
    {
        await using var porteria = Contexto(_propietario.Id, _administrador);
        await using var gestion = Contexto(_propietario.Id, _administrador);
        var contrato = await gestion.ContratosAcceso.SingleAsync(c => c.Id == _contratoVigente);
        await using var tx = await porteria.Database.BeginTransactionAsync();
        await new RegistroAccesoRepository(porteria).BloquearVigenciaDelCentroAsync(contrato.CentroId);
        var pid = ((NpgsqlConnection)porteria.Database.GetDbConnection()).ProcessID;
        using var plazo = new CancellationTokenSource(TimeSpan.FromMinutes(1));
        var cierre = CerrarAsync(gestion, _propietario.Id, _administrador,
            new CerrarContratoAccesoCommand(contrato.Id, DiaDeNegocio.Hoy(), contrato.Version), plazo.Token);
        Result resultado;
        try
        {
            await EsperaDeBloqueoEnPostgres.BloqueadaPorAsync(_cadena, pid, cierre, "el cierre espera a la entrada en curso");
            await using var edicion = Contexto(_propietario.Id, _administrador);
            var actual = await edicion.ContratosAcceso.SingleAsync(c => c.Id == _contratoVigente);
            actual.Renovar(DiaDeNegocio.Hoy().AddDays(40), _administrador, DateTime.UtcNow);
            await edicion.SaveChangesAsync();
        }
        finally
        {
            await tx.CommitAsync();
            resultado = await cierre;
        }

        resultado.Error.Codigo.Should().Be(ConcurrenciaOptimista.CodigoConflicto);
        await using var lectura = Contexto(_propietario.Id, _administrador);
        var vigente = await lectura.ContratosAcceso.SingleAsync(c => c.Id == _contratoVigente);
        vigente.Estado.Should().Be(EstadoContratoAcceso.Activo);
        vigente.FechaCierreReal.Should().BeNull();
        (await lectura.EventosBandejaSalida.AnyAsync(e => e.AgregadoId == vigente.Id
            && e.Tipo == ContratoAccesoFinalizado.TipoEstable)).Should().BeFalse();
    }

    [Fact]
    public async Task Cada_Tenant_propietario_solo_ve_su_evento_de_cierre_bajo_RLS()
    {
        var fechaCierre = DiaDeNegocio.Hoy();
        await using var propietario = Contexto(_propietario.Id, _administrador);
        await using var ajeno = Contexto(_ajeno.Id, _administradorAjeno);
        (await CerrarAsync(propietario, _propietario.Id, _administrador,
            new CerrarContratoAccesoCommand(_contratoVigente, fechaCierre,
                await propietario.ContratosAcceso.Where(c => c.Id == _contratoVigente).Select(c => c.Version).SingleAsync()))).EsExitoso.Should().BeTrue();
        (await CerrarAsync(ajeno, _ajeno.Id, _administradorAjeno,
            new CerrarContratoAccesoCommand(_contratoAjeno, fechaCierre,
                await ajeno.ContratosAcceso.Where(c => c.Id == _contratoAjeno).Select(c => c.Version).SingleAsync()))).EsExitoso.Should().BeTrue();

        // Sin filtro de EF ni predicado por Tenant: cada lectura tiene un evento propio como control positivo de RLS.
        (await propietario.EventosBandejaSalida.IgnoreQueryFilters()
            .Where(e => e.Tipo == ContratoAccesoFinalizado.TipoEstable).AsNoTracking().SingleAsync())
            .AgregadoId.Should().Be(_contratoVigente);
        (await ajeno.EventosBandejaSalida.IgnoreQueryFilters()
            .Where(e => e.Tipo == ContratoAccesoFinalizado.TipoEstable).AsNoTracking().SingleAsync())
            .AgregadoId.Should().Be(_contratoAjeno);
    }

    [Fact]
    public async Task Un_conflicto_de_version_con_el_evento_pendiente_revierte_el_cierre_y_la_bandeja_de_salida()
    {
        var versionConcurrente = Guid.NewGuid();
        var conflicto = new CambiaVersionAlGuardarCierre(
            () => Contexto(_propietario.Id, _administrador), _contratoVigente, versionConcurrente);
        await using (var escritura = Contexto(_propietario.Id, _administrador, conflicto))
        {
            var contrato = await escritura.ContratosAcceso.AsNoTracking().SingleAsync(c => c.Id == _contratoVigente);
            var comando = new CerrarContratoAccesoCommand(contrato.Id, DiaDeNegocio.Hoy(), contrato.Version);
            var cerrar = () => CerrarAsync(escritura, _propietario.Id, _administrador, comando);

            var error = (await cerrar.Should().ThrowAsync<DbUpdateConcurrencyException>()).Which;
            error.Entries.Select(e => e.Entity).OfType<ContratoAcceso>().Should().Contain(c => c.Id == _contratoVigente);
        }

        await using var lectura = Contexto(_propietario.Id, _administrador);
        var guardado = await lectura.ContratosAcceso.SingleAsync(c => c.Id == _contratoVigente);
        guardado.Version.Should().Be(versionConcurrente);
        guardado.Estado.Should().Be(EstadoContratoAcceso.Activo);
        guardado.FechaCierreReal.Should().BeNull();
        (await lectura.EventosBandejaSalida.IgnoreQueryFilters()
            .Where(e => e.Tipo == ContratoAccesoFinalizado.TipoEstable).ToListAsync()).Should().BeEmpty();
    }

    private static Task<Result> CerrarAsync(
        CaeManagerDbContext contexto, Guid tenantId, Guid usuarioId, CerrarContratoAccesoCommand comando, CancellationToken ct = default)
    {
        var usuario = new CurrentUserServiceFalso(usuarioId, Roles.Administrador, tenantOrigenId: tenantId, papel: PapelActivo.TenantDeOrigen);
        var tenant = new TenantActualAmbiental { TenantId = tenantId };
        var alcance = new AlcanceDatosService(contexto, usuario, tenant, new SesionPrivilegiadaAusente());
        var reloj = TimeProvider.System;
        var handler = new CerrarContratoAccesoCommandHandler(new ContratoAccesoRepository(contexto), alcance, contexto,
            new AutorizacionInbound(usuario), new BandejaSalidaEventos(contexto, reloj), reloj, new TransaccionDeComando(contexto), alcance, contexto);
        return handler.Handle(comando, ct);
    }

    private sealed class CambiaVersionAlGuardarCierre(
        Func<CaeManagerDbContext> abrirContextoConcurrente, Guid contratoId, Guid versionConcurrente) : SaveChangesInterceptor
    {
        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            var cambios = eventData.Context!.ChangeTracker;
            cambios.Entries<ContratoAcceso>().Should().ContainSingle(e => e.State == EntityState.Modified
                && e.Entity.Id == contratoId && e.Entity.EstadoEfectivo == EstadoContratoAcceso.Finalizado);
            cambios.Entries<EventoBandejaSalida>().Should().ContainSingle(e => e.State == EntityState.Added
                && e.Entity.AgregadoId == contratoId && e.Entity.Tipo == ContratoAccesoFinalizado.TipoEstable);

            await using var concurrente = abrirContextoConcurrente();
            var actualizados = await concurrente.ContratosAcceso.Where(c => c.Id == contratoId)
                .ExecuteUpdateAsync(s => s.SetProperty(c => c.Version, versionConcurrente), cancellationToken);
            actualizados.Should().Be(1);
            return result;
        }
    }
}
