namespace CaeManager.Domain.Integraciones;

public interface ICredencialIntegracionRepository
{
    Task<CredencialIntegracion?> ObtenerPorConexionAsync(Guid conexionIntegracionId, CancellationToken cancellationToken = default);

    void Agregar(CredencialIntegracion credencial);

    /// <summary>
    /// Guarda ya la renovación de <paramref name="renovada"/>, y solo eso: lo demás que el contexto —que en Blazor Server vive
    /// lo que el circuito— tenga sin guardar ni se guarda ni se pierde. Salga bien o mal, la credencial deja de estar cargada:
    /// un fallo no la deja pendiente para otra operación, y la lectura siguiente trae lo guardado. Sin
    /// <c>CancellationToken</c> a propósito: el proveedor ya ha renovado y puede haber invalidado el token anterior, así que
    /// quien pidió la renovación no puede cancelar que se guarde.
    /// </summary>
    Task GuardarRenovacionAsync(CredencialIntegracion renovada);
}
