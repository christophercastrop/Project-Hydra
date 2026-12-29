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
    /// <summary>Concede Administrador a la cuenta, amparado por la sesión que se nombra.</summary>
    Task<Result> ConcederAsync(
        Guid sesionPrivilegiadaId, Guid usuarioId, string motivo, Guid version, CancellationToken cancellationToken);
}
