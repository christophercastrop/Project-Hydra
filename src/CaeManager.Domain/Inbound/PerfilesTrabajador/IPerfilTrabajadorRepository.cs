namespace CaeManager.Domain.Inbound.PerfilesTrabajador;

public interface IPerfilTrabajadorRepository
{
    Task<bool> ExisteTrabajadorDelTenantAsync(Guid trabajadorId, CancellationToken cancellationToken);
    Task<bool> ActividadesActivasAsync(IReadOnlyList<string> codigosActividades, CancellationToken cancellationToken);
    Task<bool> RiesgosActivosAsync(IReadOnlyList<string> codigosRiesgos, CancellationToken cancellationToken);
    Task<PerfilTrabajador?> ObtenerAsync(Guid trabajadorId, CancellationToken cancellationToken);
    void Agregar(PerfilTrabajador perfil);
}
