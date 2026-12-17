using CaeManager.Application.Inbound.AccesoFisico.Presentes;
using CaeManager.Domain.Inbound.CoordinacionPreventiva;
using CaeManager.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace CaeManager.Infrastructure.Inbound.Persistence;

public sealed class SucesosPreventivosCentro(CaeManagerDbContext db) : ISucesosPreventivosCentro, ILectorSucesosCentro
{
    public Task<List<SucesoPreventivoCentro>> AbiertosODelDiaAsync(Guid centro, DateTime desde, DateTime hasta, CancellationToken ct) =>
        db.Set<SucesoPreventivoCentro>().AsNoTracking().Include(s => s.Medidas)
            .Where(s => s.CentroId == centro && (s.CerradoEnUtc == null || s.OcurridoEnUtc >= desde && s.OcurridoEnUtc < hasta))
            .OrderByDescending(s => s.OcurridoEnUtc).ThenByDescending(s => s.Id).ToListAsync(ct);

    public async Task<SucesoPreventivoCentro?> ParaEditarAsync(Guid centro, Guid id, CancellationToken ct)
    {
        var suceso = await db.Set<SucesoPreventivoCentro>().AsNoTracking().Include(s => s.Medidas)
            .SingleOrDefaultAsync(s => s.CentroId == centro && s.Id == id, ct);
        if (suceso is null)
            return null;

        var anterior = db.ChangeTracker.Entries<SucesoPreventivoCentro>().SingleOrDefault(e => e.Entity.Id == id);
        var medidas = db.ChangeTracker.Entries<MedidaCorrectoraCentro>().Where(e => e.Entity.SucesoId == id).ToList();
        if (anterior is { State: not EntityState.Unchanged } || medidas.Any(e => e.State != EntityState.Unchanged))
            return null;
        foreach (var entrada in medidas)
            entrada.State = EntityState.Detached;
        if (anterior is not null)
            anterior.State = EntityState.Detached;
        db.Attach(suceso);
        return suceso;
    }

    public void Agregar(SucesoPreventivoCentro suceso) => db.Add(suceso);
    public void Agregar(MedidaCorrectoraCentro medida) => db.Add(medida);

    public async Task<bool> GuardarAsync(CancellationToken ct)
    {
        try
        {
            await db.SaveChangesAsync(ct);
            return true;
        }
        catch (DbUpdateConcurrencyException) { return false; }
        catch (DbUpdateException e) when (e.InnerException is PostgresException
        {
            SqlState: "23514",
            ConstraintName: "CK_SucesoPreventivoCentro_Vigencia" or "CK_SucesoPreventivoCentro_Presencias"
                or "CK_MedidaCorrectoraCentro_Vigencia"
        })
        {
            return false;
        }
    }
}
