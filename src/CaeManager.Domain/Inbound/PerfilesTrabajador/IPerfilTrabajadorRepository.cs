namespace CaeManager.Domain.Inbound.PerfilesTrabajador;

public interface IPerfilTrabajadorRepository
{
    Task<bool> ExisteTrabajadorDelTenantAsync(Guid trabajadorId, CancellationToken cancellationToken);
    Task<bool> ActividadesActivasAsync(IReadOnlyList<string> codigosActividades, CancellationToken cancellationToken);
    Task<bool> RiesgosActivosAsync(IReadOnlyList<string> codigosRiesgos, CancellationToken cancellationToken);

    /// <summary>
    /// Serializa las declaraciones del perfil de un Trabajador por Tenant propietario y Trabajador hasta el final de la
    /// transacción en curso, y devuelve el día de negocio de la base tomado ya con el cerrojo, el mismo reloj que usa el
    /// disparador de D-1. Solo vale dentro de una transacción: fuera de ella lanza.
    /// </summary>
    Task<DateOnly> BloquearYObtenerHoyAsync(Guid trabajadorId, CancellationToken cancellationToken);

    /// <summary>La última versión del perfil del Trabajador (la de inicio más reciente, que puede ser la de mañana), o nulo.</summary>
    Task<PerfilTrabajador?> ObtenerUltimaAsync(Guid trabajadorId, CancellationToken cancellationToken);

    void Agregar(PerfilTrabajador perfil);
}
