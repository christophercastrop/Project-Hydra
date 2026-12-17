using CaeManager.Application.Inbound.FormulariosCentro;
using CaeManager.Domain.Inbound.FormulariosCentro;
using CaeManager.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace CaeManager.Infrastructure.Inbound.Persistence;

public sealed class DevolucionesFormularioCentroTec(CaeManagerDbContext db) : IDevolucionesFormularioCentroTec
{
    public bool AdmiteOperacionIndependiente =>
        db.Database.CurrentTransaction is null && System.Transactions.Transaction.Current is null;

    public async Task<EstadoDevolucionCentroTec?> ObtenerAsync(Guid generacionId, CancellationToken ct)
    {
        var ediciones = await db.Database
            .SqlQuery<bool>($"SELECT \"EdicionAnterior\" AS \"Value\" FROM public.app_inbound_tec_copia_devolvible({generacionId})")
            .ToListAsync(ct);
        if (ediciones.Count != 1)
            return null;
        var copia = await db.Set<GeneracionFormularioCentroTec>().AsNoTracking()
            .SingleOrDefaultAsync(g => g.Id == generacionId, ct);
        if (copia is null)
            return null;
        var ultima = await db.Set<DevolucionFormularioCentroTec>().AsNoTracking()
            .Where(d => d.GeneracionId == generacionId && d.TenantId == copia.TenantId)
            .OrderByDescending(d => d.NumeroVersion).FirstOrDefaultAsync(ct);
        return new(copia, ultima, ediciones[0]);
    }

    public async Task<bool> GuardarAsync(DevolucionFormularioCentroTec devolucion, CancellationToken ct)
    {
        db.Add(devolucion);
        try
        {
            await db.SaveChangesAsync(ct);
            return true;
        }
        catch (DbUpdateException e) when (e.InnerException is PostgresException
        { SqlState: "23505", ConstraintName: "UX_DevolucionFormularioTec_Version" }
            or PostgresException { SqlState: "23514", ConstraintName: "CK_DevolucionFormularioTec_Vigencia" })
        {
            return false;
        }
    }
}
