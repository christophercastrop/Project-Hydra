namespace CaeManager.Application.Configuracion;

/// <summary>
/// Serializa los dos comandos de conservación del Tenant propietario hasta el final de la transacción.
/// Devuelve el plazo general confirmado tras la espera, también al cambiar la herencia de un tipo.
/// </summary>
public interface IBloqueoPlazosConservacion
{
    Task<int?> BloquearYLeerGeneralAsync(Guid tenantId, CancellationToken cancellationToken);
}
