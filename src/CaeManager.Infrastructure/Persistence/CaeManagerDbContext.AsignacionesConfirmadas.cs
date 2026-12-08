using CaeManager.Application.Inbound.ContratosAcceso;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using NpgsqlTypes;

namespace CaeManager.Infrastructure.Persistence;

public partial class CaeManagerDbContext
{
    async Task<IReadOnlyList<AsignacionIndividualConfirmada>> IContratosAccesoQueryContext.ListarAsignacionesConfirmadasAsync(
        Guid tenantTecId, Guid? centroId, Guid? trabajadorId, CancellationToken cancellationToken)
    {
        var centro = new NpgsqlParameter("centro", NpgsqlDbType.Uuid) { Value = (object?)centroId ?? DBNull.Value };
        var trabajador = new NpgsqlParameter("trabajador", NpgsqlDbType.Uuid) { Value = (object?)trabajadorId ?? DBNull.Value };
        return await Database.SqlQuery<AsignacionIndividualConfirmada>(
            $"SELECT * FROM public.app_inbound_tce_asignaciones_confirmadas({tenantTecId}, {centro}, {trabajador})")
            .ToListAsync(cancellationToken);
    }
}
