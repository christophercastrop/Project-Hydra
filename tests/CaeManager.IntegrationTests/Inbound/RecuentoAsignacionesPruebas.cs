using CaeManager.Application.Common;
using CaeManager.Application.Inbound.ContratosAcceso.Queries.ObtenerContratosAcceso;
using CaeManager.Application.Plataforma;
using CaeManager.Infrastructure.Inbound.Autorizacion;
using CaeManager.Infrastructure.MultiTenancy;
using Microsoft.Extensions.Logging.Abstractions;

namespace CaeManager.IntegrationTests.Inbound;

internal static class RecuentoAsignacionesPruebas
{
    internal static RecuentoAsignacionesPagina Para(Guid tenantId, Guid usuarioId) =>
        new(new TenantActualAmbiental { TenantId = tenantId }, new SesionPrivilegiadaAusente(),
            new ActorAuditoriaFijoFalso(ActorAuditoria.Normal(usuarioId)), new ContadorAsignacionesPendientesTceEnBase(),
            NullLogger<RecuentoAsignacionesPagina>.Instance);
}
