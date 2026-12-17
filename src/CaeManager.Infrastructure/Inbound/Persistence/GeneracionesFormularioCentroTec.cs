using CaeManager.Application.Inbound.FormulariosCentro;
using CaeManager.Domain.Inbound.FormulariosCentro;
using CaeManager.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace CaeManager.Infrastructure.Inbound.Persistence;

public sealed class GeneracionesFormularioCentroTec(CaeManagerDbContext db) : IGeneracionesFormularioCentroTec
{
    public async Task<bool> GuardarAsync(IReadOnlyList<GeneracionFormularioCentroTec> generaciones, CancellationToken ct)
    {
        db.AddRange(generaciones);
        try
        {
            await db.SaveChangesAsync(ct);
            return true;
        }
        catch (DbUpdateException e) when (e.InnerException is PostgresException
        { SqlState: "23514", ConstraintName: "CK_GeneracionFormularioTec_Vigencia" })
        {
            return false;
        }
    }
}
