using CaeManager.Application.Inbound.ContratosAcceso.Queries.ContarAsignacionesPendientes;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Infrastructure.Inbound.Autorizacion;

public sealed class ContadorAsignacionesPendientesTceEnBase : IContadorAsignacionesPendientesTce
{
    internal static int Pendientes(Guid[] contratos) =>
        throw new InvalidOperationException("Las asignaciones pendientes solo se cuentan en PostgreSQL.");

    // El array de contratos autorizados se forma dentro de la misma sentencia. Sin contratos no hay grupo.
    public Task<int> ContarAsync(IQueryable<Guid> contratosVisibles, CancellationToken cancellationToken) =>
        contratosVisibles.GroupBy(id => 1)
            .Select(grupo => Pendientes(EF.Functions.ArrayAgg(grupo)!))
            .SingleOrDefaultAsync(cancellationToken);
}
