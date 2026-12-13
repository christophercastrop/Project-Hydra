namespace CaeManager.Domain.Inbound.ControlAcceso;

/// <summary>Los Centros de portería de cada usuario con el rol «Control de acceso». Lee y escribe solo en el Tenant activo.</summary>
public interface IUsuarioControlAccesoCentroRepository
{
    /// <summary>Una asignación de portería puede sobrevivir a la baja lógica del Centro.</summary>
    Task<bool> CentroVigenteAsync(Guid centroId, CancellationToken cancellationToken = default);

    /// <summary>Centros asignados de baja del Tenant propietario, incluso sin entradas abiertas.</summary>
    Task<IReadOnlyDictionary<Guid, (string Nombre, Guid ClienteEmpresarialId)>> CentrosDeBajaAsignadosAsync(
        IReadOnlyCollection<Guid> centrosAsignados, CancellationToken cancellationToken = default);

    /// <summary>Mantiene la vigencia de los Centros estable hasta que termine la transacción de asignación.</summary>
    Task BloquearVigenciaDeCentrosAsync(IReadOnlyCollection<Guid> centroIds);

    /// <summary>Solo los Centros asignados que están de baja y aún tienen alguna entrada abierta. Devuelve su nombre por Id.</summary>
    Task<IReadOnlyDictionary<Guid, string>> CentrosDeBajaConEntradasAbiertasAsync(
        IReadOnlyCollection<Guid> centrosAsignados, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<UsuarioControlAccesoCentro>> ObtenerDeUsuarioAsync(Guid usuarioId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Toma el candado de transacción de las asignaciones de una cuenta en el Tenant propietario: dos guardados sobre la misma
    /// cuenta se ordenan, y el segundo lee lo que el primero confirmó. Exige una transacción en curso y dura lo que ella.
    /// </summary>
    Task BloquearDeUsuarioAsync(Guid tenantId, Guid usuarioId, CancellationToken cancellationToken = default);

    void Agregar(UsuarioControlAccesoCentro asignacion);

    void Retirar(UsuarioControlAccesoCentro asignacion);
}
