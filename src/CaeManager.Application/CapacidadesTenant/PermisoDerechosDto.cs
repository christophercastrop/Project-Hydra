namespace CaeManager.Application.CapacidadesTenant;

public sealed record PermisoDerechosDto(Guid? ConcesionId, bool PuedeRecibir)
{
    public bool Concedido => ConcesionId.HasValue;
}
