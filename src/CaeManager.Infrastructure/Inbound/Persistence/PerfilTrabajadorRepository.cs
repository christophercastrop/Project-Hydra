using CaeManager.Domain.Inbound.PerfilesTrabajador;
using CaeManager.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Infrastructure.Inbound.Persistence;

public class PerfilTrabajadorRepository(CaeManagerDbContext dbContext) : IPerfilTrabajadorRepository
{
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

    public async Task<DateOnly> BloquearYObtenerHoyAsync(Guid trabajadorId, CancellationToken cancellationToken)
    {
        if (dbContext.Database.CurrentTransaction is null)
            throw new InvalidOperationException("El cerrojo del perfil del Trabajador solo vale dentro de una transacción.");

        // pg_advisory_xact_lock se suelta con el COMMIT o el ROLLBACK. La fila del Trabajador la filtra la RLS del Tenant en
        // curso: un Trabajador ajeno no toma cerrojo, y su guardado lo rechazan la RLS y la FK compuesta.
        await dbContext.Database.ExecuteSqlAsync(
            $"""
            SELECT pg_advisory_xact_lock(hashtextextended({Espacio} || t."TenantId"::text || ':' || t."Id"::text, 0))
              FROM "Trabajadores" t
             WHERE t."Id" = {trabajadorId}
            """, cancellationToken);

        // clock_timestamp(), no now(): el día de después de esperar al cerrojo, con el reloj del disparador de D-1.
        return await dbContext.Database
            .SqlQuery<DateOnly>($"""SELECT (pg_catalog.clock_timestamp() AT TIME ZONE 'Europe/Madrid')::date AS "Value" """)
            .SingleAsync(cancellationToken);
    }

    public Task<PerfilTrabajador?> ObtenerUltimaAsync(Guid trabajadorId, CancellationToken cancellationToken) =>
        dbContext.ObtenerActualAsync(
            dbContext.PerfilesTrabajador.Where(p => p.TrabajadorId == trabajadorId).OrderByDescending(p => p.VigenteDesde),
            cancellationToken);

    public void Agregar(PerfilTrabajador perfil) => dbContext.PerfilesTrabajador.Add(perfil);
}
