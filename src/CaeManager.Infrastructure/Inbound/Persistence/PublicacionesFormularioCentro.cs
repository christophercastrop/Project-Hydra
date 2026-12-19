using CaeManager.Application.Centros;
using CaeManager.Application.Inbound.FormulariosCentro;
using CaeManager.Application.Plantillas;
using CaeManager.Domain.Inbound.FormulariosCentro;
using CaeManager.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace CaeManager.Infrastructure.Inbound.Persistence;

public sealed class PublicacionesFormularioCentro(CaeManagerDbContext db) : IPublicacionesFormularioCentro
{
    public async Task<Guid?> ClienteEmpresarialAsync(Guid centroId, CancellationToken ct) =>
        (await db.Centros.Where(c => c.Id == centroId && !c.EstaEliminado)
            .ConSuClienteEmpresarial(db.Empresas).SingleOrDefaultAsync(ct))?.ClienteEmpresarialId;

    public async Task<bool> BloquearAsync(Guid centroId, Guid? requisitoId, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        await db.BloquearVigenciaDeCentrosAsync([centroId], paraEntrada: false);
        if (requisitoId is not { } id)
            return true;
        var bloqueadas = await db.Database.SqlQuery<Guid>($"""
                SELECT p."Id" AS "Value" FROM public."PlantillasRequisitos" p
                JOIN public."RequisitosPlantilla" r ON r."TenantId" = p."TenantId" AND r."PlantillaId" = p."Id"
                WHERE p."CentroId" = {centroId} AND r."Id" = {id}
                    AND p."TenantId" = (SELECT public.app_ctx_tenant_id())
                    AND NOT p."EstaEliminado" AND p."Activa" AND r."Activo"
                FOR SHARE OF p, r
                """).ToListAsync(ct);
        return bloqueadas.Count == 1;
    }

    public async Task<OrigenFormularioCentro?> OrigenAsync(Guid centroId, Guid requisitoId, Guid versionId, CancellationToken ct)
    {
        // La versión de requisitos se comprueba después de bloquear la fila hasta el COMMIT.
        var requisitos = await db.PlantillasRequisitos.AsNoTracking().Include(p => p.Requisitos)
            .SingleOrDefaultAsync(p => p.CentroId == centroId && p.Requisitos.Any(r => r.Id == requisitoId), ct);
        if (requisitos is null || !requisitos.Activa || requisitos.EstaEliminado)
            return null;
        var requisito = requisitos.Requisitos.SingleOrDefault(r => r.Id == requisitoId && r.Activo);
        if (requisito is null)
            return null;
        var plantilla = await db.PlantillasDocumento.AsNoTracking().SingleOrDefaultAsync(p =>
            p.CentroId == centroId && p.TipoDocumentoId == requisito.TipoDocumentoId && p.VersionActualId == versionId, ct);
        if (plantilla is null || plantilla.ClienteEmpresarialDe() is { } empresa && empresa != await ClienteEmpresarialAsync(centroId, ct))
            return null;
        var tipo = await db.TiposDocumento.AsNoTracking().SingleOrDefaultAsync(t => t.Id == requisito.TipoDocumentoId, ct);
        var version = await db.PlantillasDocumentoVersion.AsNoTracking().Include(v => v.Elementos)
            .SingleOrDefaultAsync(v => v.Id == versionId && v.PlantillaDocumentoId == plantilla.Id, ct);
        return tipo is null || version is null ? null : new(requisitos, tipo, plantilla, version);
    }

    public Task<PublicacionFormularioCentro?> ActivaAsync(Guid centroId, Guid publicacionId, CancellationToken ct) =>
        db.Set<PublicacionFormularioCentro>().AsTracking().SingleOrDefaultAsync(p =>
            p.CentroId == centroId && p.Id == publicacionId && p.RetiradaEnUtc == null, ct);

    public async Task<bool> GuardarAsync(PublicacionFormularioCentro publicacion, bool nueva, CancellationToken ct)
    {
        if (nueva)
            db.Add(publicacion);
        try
        {
            await db.SaveChangesAsync(ct);
            return true;
        }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException
        { SqlState: PostgresErrorCodes.UniqueViolation or PostgresErrorCodes.CheckViolation })
        {
            db.Entry(publicacion).State = EntityState.Detached;
            return false;
        }
    }
}
