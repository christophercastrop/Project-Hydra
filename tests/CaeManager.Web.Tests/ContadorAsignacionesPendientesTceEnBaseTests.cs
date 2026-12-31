using CaeManager.Application.Common;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.ContratosAcceso.Queries.ContarAsignacionesPendientes;
using CaeManager.Application.Plataforma;
using CaeManager.Application.Tests.Clientes;
using CaeManager.Infrastructure.Inbound.Autorizacion;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using FluentAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Web.Tests;

public class ContadorAsignacionesPendientesTceEnBaseTests
{
    [Fact]
    public async Task Npgsql_traduce_los_contratos_visibles_y_el_recuento_en_una_sola_sentencia()
    {
        var tenant = new TenantActualAmbiental { TenantId = Guid.NewGuid() };
        var opciones = new DbContextOptionsBuilder<CaeManagerDbContext>()
            .UseNpgsql("Host=127.0.0.1;Port=1;Database=ninguna;Timeout=1")
            .Options;
        using var contexto = new CaeManagerDbContext(opciones, new EphemeralDataProtectionProvider(), tenant);
        var contador = new ContadorQueCaptura();
        var handler = new ContarAsignacionesPendientesQueryHandler(contexto,
            new AlcanceDatosServiceFalso(tieneAccesoTotal: false, clienteIdsVisibles: [Guid.NewGuid(), Guid.NewGuid()],
                centroIdsVisibles: [Guid.NewGuid(), Guid.NewGuid()]),
            new GestionInboundPermitida(), tenant, new SesionPrivilegiadaAusente(),
            new ActorFijo(ActorAuditoria.Normal(Guid.NewGuid())), contador);

        await handler.Handle(new ContarAsignacionesPendientesQuery(), CancellationToken.None);
        Assert.NotNull(contador.Visibles);
        var sql = ContadorAsignacionesPendientesTceEnBase.Consulta(contador.Visibles).ToQueryString();

        sql.Should().MatchRegex(@"app_inbound_tce_asignaciones_pendientes""?\(array_agg\(");
        sql.Should().Contain("\"ContratosAcceso\"").And.Contain("\"TenantId\"").And.Contain("\"EstaEliminado\"");
        sql.Should().Contain("\"Estado\" = 'Activo'").And.Contain("\"FechaCierreReal\" IS NULL")
            .And.Contain("\"TenantContratistaId\" IS NOT NULL");
        sql.Should().MatchRegex(@"""ClienteEmpresarialId"" (?:= ANY|IN)\s*\(");
        sql.Should().MatchRegex(@"""CentroId"" (?:= ANY|IN)\s*\(");
        sql.Should().Contain("GROUP BY", "sin contratos visibles no debe formarse ningún grupo");
        sql.Trim().TrimEnd(';').Should().NotContain(";");

        var porContrato = ContadorAsignacionesPendientesTceEnBase.ConsultaPorContrato(contador.Visibles).ToQueryString();

        porContrato.Should().MatchRegex(@"app_inbound_tce_asignaciones_pendientes""?\(array_agg\(");
        porContrato.Should().MatchRegex(@"GROUP BY \w+\.""Id""", "el reparto agrupa por contrato, en la misma sentencia");
        porContrato.Should().Contain("\"Estado\" = 'Activo'").And.Contain("\"FechaCierreReal\" IS NULL")
            .And.Contain("\"TenantContratistaId\" IS NOT NULL");
        porContrato.Trim().TrimEnd(';').Should().NotContain(";");
    }

    private sealed class ContadorQueCaptura : IContadorAsignacionesPendientesTce
    {
        public IQueryable<Guid>? Visibles { get; private set; }

        public Task<int> ContarAsync(IQueryable<Guid> contratosVisibles, CancellationToken cancellationToken)
        {
            Visibles = contratosVisibles;
            return Task.FromResult(0);
        }

        public Task<IReadOnlyDictionary<Guid, int>> ContarPorContratoAsync(
            IQueryable<Guid> contratosVisibles, CancellationToken cancellationToken) =>
            throw new NotSupportedException("Este doble solo captura los contratos visibles del total.");
    }

    private sealed class GestionInboundPermitida : IAutorizacionInbound
    {
        public Task<bool> TieneAsync(CapacidadInbound capacidad, CancellationToken cancellationToken) =>
            Task.FromResult(capacidad == CapacidadInbound.GestionarInbound);
    }

    private sealed class ActorFijo(ActorAuditoria actor) : IActorAuditoria
    {
        public Task<ActorAuditoria> ObtenerAsync() => Task.FromResult(actor);
        public ActorAuditoria? ObtenerSiYaEstaResuelto() => actor;
    }
}
