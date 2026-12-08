namespace CaeManager.Domain.Inbound.PerfilesTrabajador;

public interface IPerfilTrabajadorRepository
{
    Task<bool> ExisteTrabajadorDelTenantAsync(Guid trabajadorId, CancellationToken cancellationToken);
    Task<bool> ActividadesActivasAsync(IReadOnlyList<string> codigosActividades, CancellationToken cancellationToken);
    Task<bool> RiesgosActivosAsync(IReadOnlyList<string> codigosRiesgos, CancellationToken cancellationToken);

    /// <summary>La última versión del perfil del Trabajador (la de inicio más reciente, que puede ser la de mañana), o nulo.</summary>
    Task<PerfilTrabajador?> ObtenerUltimaAsync(Guid trabajadorId, CancellationToken cancellationToken);

    void Agregar(PerfilTrabajador perfil);
}
