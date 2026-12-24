namespace CaeManager.Domain.Inbound.Puestos;

/// <summary>
/// Escritura de los puestos propios y de las habilitaciones del Tenant actual. Sin <c>Eliminar</c>: el runtime no tiene
/// DELETE sobre las tablas.
/// </summary>
public interface IPuestoClienteEmpresarialRepository
{
    /// <summary>El puesto con todos sus documentos, también los que ya no se piden, con tracking.</summary>
    Task<PuestoClienteEmpresarial?> ObtenerPorIdAsync(Guid id, CancellationToken cancellationToken = default);

    /// <summary>Si ese Cliente empresarial ya tiene otro puesto con ese nombre, sin distinguir mayúsculas.</summary>
    Task<bool> ExisteConNombreAsync(
        Guid clienteEmpresarialId, string nombre, Guid? excluirId = null, CancellationToken cancellationToken = default);

    void Agregar(PuestoClienteEmpresarial puesto);

    /// <summary>La habilitación de ese puesto, del catálogo común o propio, para ese Cliente empresarial, con tracking.</summary>
    Task<HabilitacionPuestoClienteEmpresarial?> ObtenerHabilitacionAsync(
        Guid clienteEmpresarialId, Guid puestoId, CancellationToken cancellationToken = default);

    void Agregar(HabilitacionPuestoClienteEmpresarial habilitacion);
}
