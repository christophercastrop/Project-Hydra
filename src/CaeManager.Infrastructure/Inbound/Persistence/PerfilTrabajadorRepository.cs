using CaeManager.Domain.Inbound.PerfilesTrabajador;
using CaeManager.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Infrastructure.Inbound.Persistence;

public class PerfilTrabajadorRepository(CaeManagerDbContext dbContext) : IPerfilTrabajadorRepository
{
    // P-6: solo puede haber una versión futura. El convenio nunca sale en la proyección.
    public async Task<IReadOnlyList<DeclaracionPerfilTrabajador>> ObtenerDosUltimasAsync(
        Guid trabajadorId, CancellationToken cancellationToken) =>
        await dbContext.PerfilesTrabajador.AsNoTracking()
            .Where(p => p.TrabajadorId == trabajadorId)
            .OrderByDescending(p => p.VigenteDesde).Take(2)
            .Select(p => new DeclaracionPerfilTrabajador(p.VigenteDesde, p.CodigoPuesto,
                p.CodigosActividades, p.CodigosRiesgos, p.Version))
            .ToListAsync(cancellationToken);

    public Task<bool> ExisteTrabajadorDelTenantAsync(Guid trabajadorId, CancellationToken cancellationToken) =>
        dbContext.Trabajadores.AnyAsync(t => t.Id == trabajadorId && t.AnonimizadoEnUtc == null, cancellationToken);

    public async Task<bool> ActividadesActivasAsync(IReadOnlyList<string> codigosActividades, CancellationToken cancellationToken)
    {
        if (codigosActividades.Count == 0)
            return true;
        var solicitados = codigosActividades.ToArray();
        var activos = await dbContext.CatalogoActividades
            .Where(a => a.Activa && solicitados.Contains(a.Codigo))
            .Select(a => a.Codigo)
            .ToListAsync(cancellationToken);
        return activos.ToHashSet(StringComparer.Ordinal).IsSupersetOf(codigosActividades);
    }

    public async Task<bool> RiesgosActivosAsync(IReadOnlyList<string> codigosRiesgos, CancellationToken cancellationToken)
    {
        if (codigosRiesgos.Count == 0)
            return true;

        var solicitados = codigosRiesgos.ToArray();
        var activos = await dbContext.CatalogoRiesgos
            .Where(r => r.Activo && solicitados.Contains(r.Codigo))
            .Select(r => r.Codigo)
            .ToListAsync(cancellationToken);
        return activos.ToHashSet(StringComparer.Ordinal).IsSupersetOf(codigosRiesgos);
    }

    /// <summary>Espacio de clave del cerrojo; la clave lleva el Tenant propietario del Trabajador, que sale de su fila.</summary>
    public const string Espacio = "app.perfil_trabajador:";

    public async Task<DateOnly?> BloquearYObtenerHoyAsync(Guid trabajadorId, CancellationToken cancellationToken)
    {
        if (dbContext.Database.CurrentTransaction is null)
            throw new InvalidOperationException("El cerrojo del perfil del Trabajador solo vale dentro de una transacción.");

        // pg_advisory_xact_lock se suelta con el COMMIT o el ROLLBACK.
        var tenantId = dbContext.TenantPropietarioId;
        await dbContext.Database.ExecuteSqlAsync(
            $"""
            SELECT pg_advisory_xact_lock(hashtextextended({Espacio} || t."TenantId"::text || ':' || t."Id"::text, 0))
              FROM "Trabajadores" t
             WHERE t."Id" = {trabajadorId} AND t."TenantId" = {tenantId}
            """, cancellationToken);

        // La purga toma primero la fila del Trabajador y luego borra sus versiones. FOR SHARE espera a esa escritura,
        // revalida la fila y la protege hasta el COMMIT. El día se toma después de ambas esperas.
        return await dbContext.Database
            .SqlQuery<DateOnly?>(
                $"""
                SELECT (pg_catalog.clock_timestamp() AT TIME ZONE 'Europe/Madrid')::date AS "Value"
                 WHERE EXISTS (
                    SELECT 1 FROM "Trabajadores" t
                     WHERE t."Id" = {trabajadorId} AND t."TenantId" = {tenantId}
                       AND NOT t."EstaEliminado" AND t."AnonimizadoEnUtc" IS NULL
                       FOR SHARE
                )
                """)
            .SingleOrDefaultAsync(cancellationToken);
    }

    public async Task<bool> CoincideVersionGuardadaAsync(PerfilTrabajador esperada, CancellationToken cancellationToken)
    {
        var persistida = await dbContext.PerfilesTrabajador.AsNoTracking().SingleOrDefaultAsync(
            p => p.Id == esperada.Id && p.Version == esperada.Version && p.TenantId == esperada.TenantId
                 && p.TrabajadorId == esperada.TrabajadorId, cancellationToken);
        return persistida is not null
            && persistida.VigenteDesde == esperada.VigenteDesde
            && persistida.CodigoPuesto == esperada.CodigoPuesto
            && persistida.CodigoConvenio == esperada.CodigoConvenio
            && persistida.CodigosActividades.SequenceEqual(esperada.CodigosActividades, StringComparer.Ordinal)
            && persistida.CodigosRiesgos.SequenceEqual(esperada.CodigosRiesgos, StringComparer.Ordinal);
    }

    public Task<PerfilTrabajador?> ObtenerUltimaAsync(Guid trabajadorId, CancellationToken cancellationToken) =>
        dbContext.ObtenerActualAsync(
            dbContext.PerfilesTrabajador.Where(p => p.TrabajadorId == trabajadorId).OrderByDescending(p => p.VigenteDesde),
            cancellationToken);

    public void Agregar(PerfilTrabajador perfil) => dbContext.PerfilesTrabajador.Add(perfil);
}
