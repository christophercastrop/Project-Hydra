using CaeManager.Application.Inbound.ContratosAcceso;
using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.AccesoFisico;
using CaeManager.Domain.Inbound.ContratosAcceso;
using CaeManager.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace CaeManager.Infrastructure.Inbound.Persistence;

/// <summary>
/// Sin <c>Eliminar</c> físico: el rol de runtime no tiene DELETE sobre <c>CredencialesAcceso</c>. Una credencial que deja
/// de valer se revoca o caduca; la fila queda como historia de quién tuvo carné y cuándo.
/// </summary>
public class CredencialAccesoRepository(CaeManagerDbContext dbContext) : ICredencialAccesoRepository
{
    public async Task<Result<T>> ConVigenciaBloqueadaAsync<T>(
        Guid contratoId, Guid tenantOrigenId, Guid trabajadorId, bool incluirTodosLosDelTenantTec,
        Func<Guid?, IReadOnlyCollection<Guid>, CancellationToken, Task<Result<T>>> operacion, CancellationToken cancellationToken)
    {
        if (dbContext.Database.CurrentTransaction is not null || System.Transactions.Transaction.Current is not null)
            throw new InvalidOperationException("La emisión de la credencial necesita su propia transacción.");

        // Con recuperación: si se pierde la respuesta del COMMIT, se comprueba antes de repetir. Cada operación que guarda
        // deja su fila de auditoría, que es lo que permite atribuirse la confirmación.
        return (Result<T>)await new TransaccionDeComando(dbContext).EjecutarConRecuperacionAsync(async ct =>
        {
            // Una foto fijada antes de esperar el cerrojo del Tenant TEC no vería la retirada confirmada.
            if (dbContext.Database.CurrentTransaction!.GetDbTransaction().IsolationLevel != System.Data.IsolationLevel.ReadCommitted)
                throw new InvalidOperationException("La comprobación de vigencia de la credencial necesita READ COMMITTED.");

            // FOR SHARE espera al UPDATE del cierre y al FOR NO KEY UPDATE de la decisión del Tenant TCE, en el contrato de
            // la instantánea y en todos los que pueden sostener el carné (A-3), y al UPDATE de la baja de sus Centros (A-4).
            await BloqueoContratosAcceso.TomarDelCarneAsync(dbContext, contratoId, tenantOrigenId, trabajadorId, incluirTodosLosDelTenantTec, ct);
            // Compartido: frente al exclusivo de RetirarTrabajadorContratoAccesoCommandHandler, no frente a otra emisión.
            await dbContext.BloquearAsignacionAsync(contratoId, trabajadorId, compartido: true, ct);

            // Una sentencia posterior a la espera en READ COMMITTED. El Tenant TCE solo lee las asignaciones
            // mediante la función autorizada. Además de Activo, el carné exige que no haya cierre real y que el Centro
            // no esté dado de baja.
            var asignaciones = await ((IContratosAccesoQueryContext)dbContext)
                .ListarAsignacionesConfirmadasAsync(tenantOrigenId, null, trabajadorId, ct);
            var clienteEmpresarialId = asignaciones.Any(a => a.ContratoAccesoId == contratoId)
                ? await dbContext.ContratosAcceso
                    .Where(c => c.Id == contratoId && c.Estado == EstadoContratoAcceso.Activo && c.FechaCierreReal == null
                                && dbContext.Centros.Any(ce => ce.Id == c.CentroId && !ce.EstaEliminado))
                    .Select(c => (Guid?)c.ClienteEmpresarialId).SingleOrDefaultAsync(ct)
                : null;
            var otros = asignaciones.Where(a => a.ContratoAccesoId != contratoId)
                .Select(a => a.ContratoAccesoId).Distinct().ToArray();
            return await operacion(clienteEmpresarialId, otros, ct);
        }, cancellationToken);
    }

    // now() es el inicio de la transacción: la misma expresión que app_inbound_asignaciones_confirmadas y las demás lecturas.
    public Task<DateOnly> DiaDeLaTransaccionAsync(CancellationToken cancellationToken) =>
        dbContext.Database.CurrentTransaction is null
            ? throw new InvalidOperationException("El día de la transacción solo se lee dentro de ella.")
            : dbContext.Database.SqlQuery<DateOnly>($"SELECT (now() AT TIME ZONE 'Europe/Madrid')::date AS \"Value\"")
                .SingleAsync(cancellationToken);

    // Las lecturas con seguimiento pasan por ObtenerActualAsync, como los demás repositorios de agregados versionados: el
    // contexto vive lo que el circuito y, tras emitir, conserva la credencial rastreada. Si otra sesión la regenera o la revoca,
    // una lectura normal devolvería la copia de entonces y la comparación con la versión que vio el diálogo
    // (ConcurrenciaOptimista.Verificar) daría un conflicto falso que se repetiría en cada intento.
    public Task<CredencialAcceso?> ObtenerPorIdAsync(Guid id, CancellationToken cancellationToken = default) =>
        dbContext.ObtenerActualAsync(dbContext.CredencialesAcceso.Where(c => c.Id == id), cancellationToken);

    public Task<CredencialAcceso?> ObtenerParaComprobarAsync(Guid id, CancellationToken cancellationToken = default) =>
        dbContext.CredencialesAcceso.AsNoTracking().FirstOrDefaultAsync(c => c.Id == id, cancellationToken);

    public Task<CredencialAcceso?> ObtenerEmitidaDelTrabajadorAsync(
        Guid tenantOrigenId, Guid trabajadorOrigenId, CancellationToken cancellationToken = default) =>
        dbContext.ObtenerActualAsync(
            dbContext.CredencialesAcceso.Where(c => c.TenantOrigenId == tenantOrigenId && c.TrabajadorOrigenId == trabajadorOrigenId
                                                    && c.Estado == EstadoCredencialAcceso.Emitida),
            cancellationToken);

    // Con el filtro global del Tenant y la RLS: la serie de otro Tenant TCE que acredite al mismo Trabajador no cuenta ni se ve.
    public Task<int?> ObtenerUltimaSerieDelTrabajadorAsync(
        Guid tenantOrigenId, Guid trabajadorOrigenId, CancellationToken cancellationToken = default) =>
        dbContext.CredencialesAcceso
            .Where(c => c.TenantOrigenId == tenantOrigenId && c.TrabajadorOrigenId == trabajadorOrigenId)
            .MaxAsync(c => (int?)c.Serie, cancellationToken);

    public async Task<IReadOnlyList<CredencialAcceso>> ListarDeLosTrabajadoresAsync(
        IReadOnlyCollection<Guid> trabajadorOrigenIds, CancellationToken cancellationToken = default) =>
        trabajadorOrigenIds.Count == 0
            ? []
            : await dbContext.CredencialesAcceso.AsNoTracking()
                .Where(c => trabajadorOrigenIds.Contains(c.TrabajadorOrigenId))
                .ToListAsync(cancellationToken);

    public void Agregar(CredencialAcceso credencial) => dbContext.CredencialesAcceso.Add(credencial);
}
