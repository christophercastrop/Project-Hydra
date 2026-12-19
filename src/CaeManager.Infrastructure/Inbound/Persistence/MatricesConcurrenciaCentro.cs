using CaeManager.Application.Centros;
using CaeManager.Application.Inbound.AccesoFisico.Presentes;
using CaeManager.Domain.Inbound.CoordinacionPreventiva;
using CaeManager.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace CaeManager.Infrastructure.Inbound.Persistence;

public sealed class MatricesConcurrenciaCentro(CaeManagerDbContext db) : IMatricesConcurrenciaCentro
{
    public async Task<bool> TodasActivasAsync(Guid[] actividades, CancellationToken ct) =>
        actividades.Length == 0 || await db.CatalogoActividades.CountAsync(a => a.Activa && actividades.Contains(a.Id), ct)
            == actividades.Length;

    public async Task<Guid?> ClienteEmpresarialAsync(Guid centroId, CancellationToken ct) =>
        (await db.Centros.Where(c => c.Id == centroId && !c.EstaEliminado)
            .ConSuClienteEmpresarial(db.Empresas).SingleOrDefaultAsync(ct))?.ClienteEmpresarialId;

    public async Task BloquearAsync(Guid centroId, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        await db.BloquearVigenciaDeCentrosAsync([centroId], paraEntrada: false);
    }

    public Task<MatrizConcurrenciaCentro?> ActualAsync(Guid centroId, CancellationToken ct) =>
        db.Set<MatrizConcurrenciaCentro>().AsNoTracking()
            .Where(m => m.CentroId == centroId).OrderByDescending(m => m.Revision).FirstOrDefaultAsync(ct);

    public async Task<bool> GuardarAsync(MatrizConcurrenciaCentro revision, CancellationToken ct)
    {
        db.Add(revision);
        try
        {
            await db.SaveChangesAsync(ct);
            return true;
        }
        catch (DbUpdateException e) when (e.InnerException is PostgresException
        { SqlState: "23505", ConstraintName: "UX_MatrizConcurrenciaCentro_Revision" }
            or PostgresException { SqlState: "23514", ConstraintName: "CK_MatrizConcurrenciaCentro_Vigencia" })
        {
            return false;
        }
    }
}
