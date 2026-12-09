namespace CaeManager.Domain.Inbound.ControlAcceso;

/// <summary>Los Centros de portería de cada usuario con el rol «Control de acceso». Lee y escribe solo en el Tenant activo.</summary>
public interface IUsuarioControlAccesoCentroRepository
{
    Task<IReadOnlyList<UsuarioControlAccesoCentro>> ObtenerDeUsuarioAsync(Guid usuarioId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Toma el candado de transacción de las asignaciones de una cuenta en el Tenant propietario: dos guardados sobre la misma
    /// cuenta se ordenan, y el segundo lee lo que el primero confirmó. Exige una transacción en curso y dura lo que ella.
    /// </summary>
    Task BloquearDeUsuarioAsync(Guid tenantId, Guid usuarioId, CancellationToken cancellationToken = default);

    void Agregar(UsuarioControlAccesoCentro asignacion);

    void Retirar(UsuarioControlAccesoCentro asignacion);
}
