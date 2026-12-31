using CaeManager.Domain.Common;

namespace CaeManager.Application.Plataforma;

/// <summary>
/// La escritura de <c>ConcederAdministradorPorPlataformaCommand</c>: la conexión de una Sesión
/// Privilegiada es de solo lectura, y <c>app_conceder_administrador_por_plataforma</c> es su única
/// puerta para este acto. El adaptador contrasta la versión de la cuenta bajo los bloqueos
/// de Administradores del Tenant propietario y de cartera. La función revalida la autorización
/// y audita en esa misma transacción.
/// </summary>
public interface IConcesionAdministradorPorPlataforma
{
    /// <summary>Comprueba el rol visto bajo los bloqueos del Tenant objetivo de la sesión y de la cartera de la cuenta.</summary>
    Task<Result> ConcederAsync(
        Guid sesionPrivilegiadaId, Guid usuarioId, string motivo, Guid tenantObjetivoId, string rolVisto, Guid version, CancellationToken cancellationToken);
}
