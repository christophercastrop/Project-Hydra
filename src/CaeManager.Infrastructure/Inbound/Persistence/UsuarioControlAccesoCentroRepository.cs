using CaeManager.Domain.Inbound.ControlAcceso;
using CaeManager.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Infrastructure.Inbound.Persistence;

public class UsuarioControlAccesoCentroRepository(CaeManagerDbContext dbContext) : IUsuarioControlAccesoCentroRepository
{
    /// <summary>Espacio de clave del candado: no lo comparte con ningún otro <c>pg_advisory_xact_lock</c> del repositorio.</summary>
    public const string Espacio = "app.control_acceso_centros:";

    public Task<bool> CentroVigenteAsync(Guid centroId, CancellationToken cancellationToken = default) =>
        dbContext.Centros.AnyAsync(c => c.Id == centroId && !c.EstaEliminado, cancellationToken);

    public async Task<IReadOnlyList<UsuarioControlAccesoCentro>> ObtenerDeUsuarioAsync(
        Guid usuarioId, CancellationToken cancellationToken = default) =>
        await dbContext.UsuariosControlAccesoCentro.Where(a => a.UsuarioId == usuarioId).ToListAsync(cancellationToken);

    public Task BloquearDeUsuarioAsync(Guid tenantId, Guid usuarioId, CancellationToken cancellationToken = default)
    {
        // Fuera de una transacción el candado se soltaría al terminar la sentencia y no ordenaría nada.
        if (dbContext.Database.CurrentTransaction is null)
            throw new InvalidOperationException("El candado de Centros de Control de acceso exige una transacción en curso.");

        var clave = $"{Espacio}{tenantId}:{usuarioId}";
        return dbContext.Database.ExecuteSqlAsync(
            $"SELECT pg_advisory_xact_lock(hashtextextended({clave}, 0))", cancellationToken);
    }

    public void Agregar(UsuarioControlAccesoCentro asignacion) => dbContext.UsuariosControlAccesoCentro.Add(asignacion);

    public void Retirar(UsuarioControlAccesoCentro asignacion) => dbContext.UsuariosControlAccesoCentro.Remove(asignacion);
}
