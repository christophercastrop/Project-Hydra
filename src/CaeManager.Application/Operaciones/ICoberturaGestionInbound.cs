namespace CaeManager.Application.Operaciones;

/// <summary>Existencia de al menos una Asignación de Cartera efectiva de Gestor CAE en el Tenant propietario.</summary>
public interface ICoberturaGestionInbound
{
    Task<bool> HayGestorAsync(Guid propietarioTenantId, DateTime ahora, CancellationToken ct);
}
