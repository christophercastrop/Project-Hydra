using CaeManager.Domain.Inbound.Requisitos;
using CaeManager.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace CaeManager.Infrastructure.Inbound.Persistence;

/// <summary>
/// Equivalencias entre documentos (IN-07). El filtro de Tenant y la RLS acotan las filas. Se lee con
/// <see cref="ConcurrenciaContexto.ObtenerActualAsync"/> porque en Blazor Server el contexto vive lo que el circuito: sin la
/// relectura, la versión de pantalla se compararía con una rastreada de antes.
/// </summary>
public class EquivalenciaDocumentalRepository(CaeManagerDbContext dbContext) : IEquivalenciaDocumentalRepository
{
    /// <summary>
    /// Nombre real del índice único filtrado por <c>Activa</c> (AnadeEsquemaRequisitosOla1): EF, con el límite de 63
    /// caracteres de PostgreSQL, lo recortó y le puso la tilde al generar la migración.
    /// </summary>
    internal const string IndiceUnaActivaPorTipoYRequisito = "IX_EquivalenciasDocumentales_TenantId_TipoDocumentoId_Requisit~";

    public Task<EquivalenciaDocumental?> ObtenerPorIdAsync(Guid id, CancellationToken cancellationToken = default) =>
        dbContext.ObtenerActualAsync(dbContext.EquivalenciasDocumentales.Where(e => e.Id == id), cancellationToken);

    public Task<bool> ExisteActivaAsync(Guid tipoDocumentoId, Guid requisitoId, CancellationToken cancellationToken = default) =>
        dbContext.EquivalenciasDocumentales.AsNoTracking()
            .AnyAsync(e => e.Activa && e.TipoDocumentoId == tipoDocumentoId && e.RequisitoId == requisitoId, cancellationToken);

    public void Agregar(EquivalenciaDocumental equivalencia) => dbContext.EquivalenciasDocumentales.Add(equivalencia);

    public async Task<bool> GuardarAltaAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            await dbContext.SaveChangesAsync(cancellationToken);
            return true;
        }
        // Solo el índice único de una activa por tipo y requisito, no cualquier 23505 (mismo criterio que
        // ConcesionCapacidadTenantRepository.GuardarConcesionAsync).
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException
        {
            SqlState: PostgresErrorCodes.UniqueViolation,
            ConstraintName: IndiceUnaActivaPorTipoYRequisito
        })
        {
            // La base rechazó el lote entero, auditoría incluida: no puede reintentarse en un guardado posterior.
            ConcurrenciaContexto.DescartarLoteFallido(dbContext);
            return false;
        }
    }
}
