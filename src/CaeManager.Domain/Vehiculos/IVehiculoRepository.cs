namespace CaeManager.Domain.Vehiculos;

public interface IVehiculoRepository
{
    Task<Vehiculo?> ObtenerPorIdAsync(Guid id, CancellationToken cancellationToken = default);

    /// <summary>Si un Vehículo activo del Tenant propietario tiene la matrícula, comparada como se guarda.</summary>
    Task<bool> ExisteConMatriculaAsync(string numeroPlaca, Guid? excluirId = null, CancellationToken cancellationToken = default);

    /// <summary>
    /// La Empresa o Subcontrata a la que pertenece el Vehículo de la papelera con esa matrícula, limitado al Tenant
    /// propietario, o <c>null</c>. El índice <c>IX_Vehiculos_TenantId_NumeroPlaca</c> incluye a los eliminados. Devuelve lo
    /// justo para comprobar si quien actúa alcanza ese Vehículo (<c>VehiculoEliminadoVisibleAsync</c>).
    /// </summary>
    Task<PertenenciaVehiculoEnPapelera?> ObtenerPertenenciaEnPapeleraAsync(string numeroPlaca, CancellationToken cancellationToken = default);

    void Agregar(Vehiculo vehiculo);
    void QuitarConductor(VehiculoTrabajador conductor);
}

/// <summary>La Empresa o Subcontrata a la que pertenece un Vehículo de la papelera.</summary>
public sealed record PertenenciaVehiculoEnPapelera(Guid? EmpresaId, Guid? SubcontrataId);
