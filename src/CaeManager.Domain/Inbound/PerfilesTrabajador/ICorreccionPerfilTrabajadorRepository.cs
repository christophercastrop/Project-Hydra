namespace CaeManager.Domain.Inbound.PerfilesTrabajador;

public interface ICorreccionPerfilTrabajadorRepository
{
    Task<CorreccionPerfilTrabajador?> ObtenerUltimaAsync(
        Guid contratoAccesoId, Guid tenantOrigenId, Guid trabajadorOrigenId, CancellationToken cancellationToken);

    Task<CorreccionPerfilTrabajador?> ObtenerVigenteAsync(
        Guid contratoAccesoId, Guid tenantOrigenId, Guid trabajadorOrigenId, DateOnly dia, CancellationToken cancellationToken);

    void Agregar(CorreccionPerfilTrabajador correccion);
}
