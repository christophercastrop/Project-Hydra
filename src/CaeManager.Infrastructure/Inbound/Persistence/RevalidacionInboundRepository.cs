using CaeManager.Domain.Inbound.EvidenciasInbound;
using CaeManager.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Infrastructure.Inbound.Persistence;

public sealed class RevalidacionInboundRepository(CaeManagerDbContext db) : IRevalidacionInboundRepository
{
    public void Agregar(RevalidacionRequisitoInbound solicitud) => db.Add(solicitud);

    public async Task<bool> BloquearEdicionAsync(Guid tenantId, Guid[] contratos, CancellationToken ct)
    {
        if (!await BloquearOrdenAltaAsync(db, tenantId, ct))
            return false;
        return await BloquearContratosAsync(db, tenantId, contratos, ct);
    }

    /// <summary>Serializa con las altas. El resultado indica además si se pueden insertar revalidaciones.</summary>
    internal static async Task<bool> BloquearOrdenAltaAsync(CaeManagerDbContext db, Guid tenantId, CancellationToken ct)
    {
        if (db.Database.CurrentTransaction is null)
            throw new InvalidOperationException("El bloqueo del orden de alta exige una transacción.");

        // Misma llave que asigna el orden de alta. Las altas que esperen ya verán el criterio nuevo.
        var permiso = await db.Database.SqlQuery<bool>($"""
            SELECT has_table_privilege(current_user, 'public."RevalidacionesRequisitoInbound"', 'INSERT') AS "Value"
            FROM pg_catalog.pg_advisory_xact_lock(pg_catalog.hashtextextended('inbound.orden_requisitos:' || {tenantId}::text, 0))
            """).ToListAsync(ct);
        return permiso is [true];
    }

    internal static async Task<bool> BloquearContratosAsync(CaeManagerDbContext db, Guid tenantId, Guid[] contratos, CancellationToken ct,
        bool conEvidencias = false)
    {
        // La confirmación de una Asignación toma FOR NO KEY UPDATE del contrato. Las nuevas evidencias
        // y participaciones lo referencian por FK. Releer en otra sentencia tras esperar esas altas.
        var filas = await BloquearFilasAsync(db, tenantId, contratos, evidencias: false, ct);
        if (filas != contratos.Length)
            return false;
        if (conEvidencias && filas > 0)
            await BloquearFilasAsync(db, tenantId, contratos, evidencias: true, ct);
        return true;
    }

    private static async Task<int> BloquearFilasAsync(CaeManagerDbContext db, Guid tenantId, Guid[] contratos,
        bool evidencias, CancellationToken ct)
    {
        var filas = await db.Database.SqlQuery<Guid>(evidencias switch
        {
            false => $"""
                SELECT "Id" AS "Value" FROM public."ContratosAcceso"
                WHERE "TenantId" = {tenantId} AND "Id" = ANY({contratos})
                ORDER BY "Id" FOR UPDATE
                """,
            true => $"""
                SELECT "Id" AS "Value" FROM public."EvidenciasInbound"
                WHERE "TenantId" = {tenantId} AND "ContratoAccesoId" = ANY({contratos})
                ORDER BY "Id" FOR SHARE
                """
        }).ToListAsync(ct);
        return filas.Count;
    }

    public async Task<bool> BloquearAjustesAsync(Guid contratoId, CancellationToken ct)
    {
        if (db.Database.CurrentTransaction is null)
            throw new InvalidOperationException("La revalidación requiere una transacción para bloquear los ajustes.");
        // Los comandos de ajuste toman FOR SHARE del mismo contrato antes de escribir.
        var bloqueados = await db.Database.SqlQuery<Guid>($"""
            SELECT "Id" AS "Value" FROM public."ContratosAcceso"
            WHERE "Id" = {contratoId}
            FOR NO KEY UPDATE
            """).ToListAsync(ct);
        return bloqueados.Count == 1;
    }

    public async Task<RevalidacionRequisitoInbound?> ParaDecisionAsync(Guid contratoId, Guid solicitudId, CancellationToken ct)
    {
        // La migración de lectura no concede la escritura. Evitar incluso abrir un archivo en esa fase.
        if (!await db.Database.SqlQuery<bool>($"""
            SELECT has_table_privilege(current_user, 'public."DecisionesRevalidacionInbound"', 'INSERT')
                AND has_column_privilege(current_user, 'public."DecisionesRevalidacionInbound"', 'Estado', 'UPDATE') AS "Value"
            """).SingleAsync(ct))
            return null;

        return await db.Set<RevalidacionRequisitoInbound>().Include(s => s.Decisiones)
            .SingleOrDefaultAsync(s => s.Id == solicitudId && s.ContratoAccesoId == contratoId, ct);
    }
}
