namespace CaeManager.Domain.Integraciones;

public interface ICredencialIntegracionRepository
{
    /// <summary>
    /// La credencial con lo que hay guardado y no con lo que el contexto —que en Blazor Server vive lo que el circuito— ya tenía
    /// cargado: otro circuito o la ingesta pueden haberla renovado, y el refresh token de antes puede haber dejado de valer. Una
    /// con cambios sin guardar en este contexto se devuelve tal cual. Null si no existe o el contexto no la ve.
    /// </summary>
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
