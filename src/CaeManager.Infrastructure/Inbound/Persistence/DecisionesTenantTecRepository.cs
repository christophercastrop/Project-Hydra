using CaeManager.Domain.Inbound.ConsentimientoLectura;
using CaeManager.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Infrastructure.Inbound.Persistence;

/// <summary>
/// Sin <c>Eliminar</c>: la confirmación del par se sustituye y la asignación se retira, una vez cada una; el rol de runtime
/// no tiene DELETE sobre sus tablas y los disparadores de B-09a y B-09a2 impiden reabrir una fila cerrada. Los índices únicos
/// filtrados (una confirmación vigente por par, una asignación vigente por contrato y Trabajador) cierran la carrera entre
/// dos altas simultáneas que la comprobación previa de los handlers no ve.
/// </summary>
public class DecisionesTenantTecRepository(CaeManagerDbContext dbContext) : IDecisionesTenantTecRepository
{
    public Task<ConfirmacionTenantTce?> ObtenerConfirmacionVigenteAsync(Guid tenantTceId, CancellationToken cancellationToken = default) =>
        dbContext.ConfirmacionesTenantTce.FirstOrDefaultAsync(
            c => c.TenantTceId == tenantTceId && c.SustituidaEnUtc == null, cancellationToken);

    public void AgregarConfirmacion(ConfirmacionTenantTce confirmacion) => dbContext.ConfirmacionesTenantTce.Add(confirmacion);

    public async Task<AsignacionTrabajadorContratoAcceso?> ObtenerAsignacionVigenteAsync(
        Guid contratoAccesoId, Guid trabajadorId, CancellationToken cancellationToken = default)
    {
        await BloquearParejaAsync(contratoAccesoId, trabajadorId, cancellationToken);
        return await dbContext.AsignacionesTrabajadorContratoAcceso.FirstOrDefaultAsync(
            // El mismo criterio que IX_AsignacionesTrabajadorContrato_UnaVigente: una Rechazada no ocupa el hueco.
            a => a.ContratoAccesoId == contratoAccesoId && a.TrabajadorId == trabajadorId && a.RetiradaEnUtc == null
                 && a.Estado != EstadoAsignacionTrabajadorContrato.Rechazada,
            cancellationToken);
    }

    public Task<AsignacionTrabajadorContratoAcceso?> ObtenerAsignacionPorIdAsync(Guid asignacionId, CancellationToken cancellationToken = default) =>
        dbContext.AsignacionesTrabajadorContratoAcceso.FirstOrDefaultAsync(a => a.Id == asignacionId, cancellationToken);

    public async Task<AsignacionTrabajadorContratoAcceso?> ReleerParaRetirarAsync(
        AsignacionTrabajadorContratoAcceso asignacion, CancellationToken cancellationToken = default)
    {
        if (dbContext.Database.CurrentTransaction is null)
            throw new InvalidOperationException("Releer la asignación para retirarla requiere una transacción.");

        if (dbContext.TenantPropietarioId is not { } tenantId || tenantId == Guid.Empty || asignacion.TenantId != tenantId)
            return null;

        // La decisión del Tenant TCE toma la fila sin pasar por el cerrojo de la pareja.
        await dbContext.Database.ExecuteSqlAsync(
            $"""
            SELECT 1 FROM public."AsignacionesTrabajadorContratoAcceso"
             WHERE "TenantId" = {tenantId} AND "Id" = {asignacion.Id}
             FOR UPDATE
            """, cancellationToken);
        // Otra consulta con seguimiento devolvería la misma instancia con el estado anterior al bloqueo.
        var entrada = dbContext.Entry(asignacion);
        await entrada.ReloadAsync(cancellationToken);
        return entrada.State == EntityState.Detached ? null : asignacion;
    }

    public void AgregarAsignacion(AsignacionTrabajadorContratoAcceso asignacion) =>
        dbContext.AsignacionesTrabajadorContratoAcceso.Add(asignacion);

    public Task BloquearAsignacionParaRetirarAsync(Guid contratoAccesoId, Guid trabajadorId, CancellationToken cancellationToken = default) =>
        BloquearParejaAsync(contratoAccesoId, trabajadorId, cancellationToken);

    private Task BloquearParejaAsync(Guid contratoAccesoId, Guid trabajadorId, CancellationToken cancellationToken)
    {
        // Fuera de una transacción, pg_advisory_xact_lock se soltaría al acabar la propia sentencia.
        if (dbContext.Database.CurrentTransaction is null)
            throw new InvalidOperationException("Asignar o retirar un Trabajador requiere bloquear la pareja dentro de su transacción.");
        return dbContext.BloquearAsignacionAsync(contratoAccesoId, trabajadorId, compartido: false, cancellationToken);
    }
}
