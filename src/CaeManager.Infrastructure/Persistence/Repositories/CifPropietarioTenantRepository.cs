using CaeManager.Domain.Tenants;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace CaeManager.Infrastructure.Persistence.Repositories;

/// <summary>
/// Inserta el CIF del Tenant propietario y traduce el 23505 de sus dos claves únicas, por nombre de restricción (mismo
/// patrón que <see cref="ProductoContratadoRepository"/>). No lee la tabla: <c>cae_app_aprovisionamiento</c>, el rol con
/// el que escribe <c>MarcarTenantComoParticipanteTecCommand</c>, solo tiene INSERT sobre ella, y el INSERT no lleva
/// RETURNING porque la clave la pone el dominio (<c>ValueGeneratedNever</c>) y no hay columnas generadas.
/// </summary>
public class CifPropietarioTenantRepository(CaeManagerDbContext dbContext) : ICifPropietarioTenantRepository
{
    /// <summary>Nombre de la clave primaria (<c>TenantId</c>) en la migración que crea la tabla.</summary>
    internal const string ClavePrimaria = "PK_CifsPropietarioTenant";

    /// <summary>Nombre del índice único de <c>Cif</c> (DM-5) en la migración que crea la tabla.</summary>
    internal const string IndiceUnicoCif = "IX_CifsPropietarioTenant_Cif";

    public async Task<ResultadoDeclaracionCifPropietario> GuardarDeclarandoAsync(
        CifPropietarioTenant cif, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(cif);
        dbContext.CifsPropietarioTenant.Add(cif);

        try
        {
            await dbContext.SaveChangesAsync(cancellationToken);
            return ResultadoDeclaracionCifPropietario.Declarado;
        }
        // Solo el 23505 de una de las dos claves de esta tabla; cualquier otro error se propaga. Lo que el guardado
        // fallido deja en el ChangeTracker (el CIF, la marca y sus registros de auditoría) lo vacía
        // ITransaccionDeComando al deshacer, porque quien llama devuelve un fallo.
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation } pg
                                           && pg.ConstraintName is ClavePrimaria or IndiceUnicoCif)
        {
            // Si el mismo Tenant vuelve a declarar el mismo CIF chocan las dos; PostgreSQL informa de la primera que
            // comprueba, y el resultado es un fallo en los dos casos.
            return pg.ConstraintName == ClavePrimaria
                ? ResultadoDeclaracionCifPropietario.TenantConCifDeclarado
                : ResultadoDeclaracionCifPropietario.CifYaDeclarado;
        }
    }
}
