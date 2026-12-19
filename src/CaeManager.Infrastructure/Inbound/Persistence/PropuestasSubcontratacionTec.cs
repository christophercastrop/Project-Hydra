using CaeManager.Application.Inbound.ConsentimientoLectura;
using CaeManager.Domain.Inbound.ConsentimientoLectura;
using CaeManager.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Infrastructure.Inbound.Persistence;

public sealed class PropuestasSubcontratacionTec(CaeManagerDbContext db) : IPropuestasSubcontratacionTec
{
    private DbSet<PropuestaSubcontratacionTec> Propuestas => db.Set<PropuestaSubcontratacionTec>();

    public void Agregar(PropuestaSubcontratacionTec propuesta) => Propuestas.Add(propuesta);

    public Task<bool> ConfirmadaAsync(Guid id, Guid tenantTecId, Guid actor, DateTime? retirada, CancellationToken ct) =>
        Propuestas.AsNoTracking().AnyAsync(p => p.Id == id && p.TenantId == tenantTecId &&
            (retirada == null ? p.PropuestaPorUsuarioId == actor
                : p.RetiradaPorUsuarioId == actor && p.RetiradaEnUtc == retirada), ct);

    public Task<PropuestaSubcontratacionTec?> ParaRetirarAsync(Guid id, Guid tenantTecId, CancellationToken ct) =>
        Propuestas.SingleOrDefaultAsync(p => p.Id == id && p.TenantId == tenantTecId && p.RetiradaEnUtc == null, ct);

    public async Task<IReadOnlyList<ResumenPropuestaTec>> ConsultarAsync(Guid tenantTecId, Guid? contratoId,
        bool incluirRetiradas, Guid? despuesDe, CancellationToken ct)
    {
        var consulta = Propuestas.AsNoTracking().Where(p => p.TenantId == tenantTecId);
        if (contratoId is { } contrato)
            consulta = consulta.Where(p => p.ContratoAccesoId == contrato);
        if (!incluirRetiradas)
            consulta = consulta.Where(p => p.RetiradaEnUtc == null);
        if (despuesDe is { } cursor)
            consulta = consulta.Where(p => p.Id.CompareTo(cursor) > 0);
        return await consulta.OrderBy(p => p.Id).Take(ObtenerPropuestasSubcontratacionTecQueryHandler.TamanoPagina + 1)
            .Select(p => new ResumenPropuestaTec(p.Id, p.ContratoAccesoId, p.CentroId, p.TenantTceId,
                p.EmpresaPropuestaId, p.FechaAltaSolicitada, p.PropuestaEnUtc, p.RetiradaEnUtc))
            .ToListAsync(ct);
    }
}
