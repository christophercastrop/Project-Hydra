using CaeManager.Application.Inbound.InformacionCentro;
using CaeManager.Domain.Inbound.InformacionCentro;
using CaeManager.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Infrastructure.Inbound.Persistence;

public sealed class CuestionariosInduccionCentro(CaeManagerDbContext db) : ICuestionariosInduccionCentro
{
    public Task<InduccionPublicada?> LeerAsync(Guid documentoId, CancellationToken ct) =>
        db.DocumentosInformacionCentro.AsNoTracking().Include(d => d.Versiones).AsSingleQuery()
            .Where(d => d.Id == documentoId && db.Centros.Any(c => c.Id == d.CentroId && !c.EstaEliminado))
            .Select(d => new InduccionPublicada(d, db.Set<CuestionarioInduccionCentro>()
                .Where(q => q.TenantId == d.TenantId && d.Versiones.Any(v =>
                    v.Id == q.VersionInformacionId && v.SustituidaEnUtc == null))
                .OrderByDescending(q => q.Revision).FirstOrDefault()))
            .SingleOrDefaultAsync(ct);

    public void Agregar(CuestionarioInduccionCentro cuestionario) => db.Add(cuestionario);
}
