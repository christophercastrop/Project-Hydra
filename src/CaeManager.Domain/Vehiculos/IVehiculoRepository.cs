namespace CaeManager.Domain.Vehiculos;

public interface IVehiculoRepository
{
    Task<Vehiculo?> ObtenerPorIdAsync(Guid id, CancellationToken cancellationToken = default);

    /// <summary>Si un Vehículo activo del Tenant propietario tiene la matrícula, comparada como se guarda.</summary>
    Task<bool> ExisteConMatriculaAsync(string numeroPlaca, Guid? excluirId = null, CancellationToken cancellationToken = default);

    /// <summary>
    /// El Vehículo de la papelera con esa matrícula, limitado al Tenant propietario, o <c>null</c>. El índice
    /// <c>IX_Vehiculos_TenantId_NumeroPlaca</c> incluye a los eliminados. Quien lo use comprueba antes de contar nada si quien
    /// actúa alcanza ese Vehículo (<c>VehiculoEliminadoVisibleAsync</c>).
    /// </summary>
    Task<VehiculoEnPapelera?> ObtenerEnPapeleraAsync(string numeroPlaca, CancellationToken cancellationToken = default);

    void Agregar(Vehiculo vehiculo);
    void QuitarConductor(VehiculoTrabajador conductor);
}

/// <summary>Un Vehículo de la papelera: lo que hace falta para decidir si se alcanza y para reconocerlo antes de restaurarlo.</summary>
public sealed record VehiculoEnPapelera(Guid Id, Guid? EmpresaId, Guid? SubcontrataId, string Nombre, string Modelo);
