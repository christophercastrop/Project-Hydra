using CaeManager.Application.Inbound.ContratosAcceso.Queries.ContarAsignacionesPendientes;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Infrastructure.Inbound.Autorizacion;

public sealed class ContadorAsignacionesPendientesTceEnBase : IContadorAsignacionesPendientesTce
{
    internal static int Pendientes(Guid[] contratos) =>
        throw new InvalidOperationException("Las asignaciones pendientes solo se cuentan en PostgreSQL.");

    public Task<int> ContarAsync(IQueryable<Guid> contratosVisibles, CancellationToken cancellationToken) =>
        Consulta(contratosVisibles).SingleOrDefaultAsync(cancellationToken);

    public async Task<IReadOnlyDictionary<Guid, int>> ContarPorContratoAsync(
        IQueryable<Guid> contratosVisibles, CancellationToken cancellationToken) =>
        await ConsultaPorContrato(contratosVisibles).ToDictionaryAsync(p => p.Key, p => p.Value, cancellationToken);

    // Sin contratos no hay grupo. EF necesita la proyección de los identificadores para traducir ArrayAgg.
    internal static IQueryable<int> Consulta(IQueryable<Guid> contratosVisibles) =>
        contratosVisibles.GroupBy(id => 1)
            .Select(grupo => Pendientes(EF.Functions.ArrayAgg(grupo.Select(id => id))!));

    // La misma función, una vez por contrato y en una sola sentencia.
    internal static IQueryable<KeyValuePair<Guid, int>> ConsultaPorContrato(IQueryable<Guid> contratosVisibles) =>
        contratosVisibles.GroupBy(id => id)
            .Select(grupo => new KeyValuePair<Guid, int>(
                grupo.Key, Pendientes(EF.Functions.ArrayAgg(grupo.Select(id => id))!)));
}
