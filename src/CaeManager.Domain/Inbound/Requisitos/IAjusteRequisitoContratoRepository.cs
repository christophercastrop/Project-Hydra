using CaeManager.Domain.Inbound.ContratosAcceso;

namespace CaeManager.Domain.Inbound.Requisitos;

/// <summary>
/// Escritura de los ajustes por contrato y requisito (B15b-5). Sin <c>Eliminar</c>: un ajuste se acaba o se anula, no se
/// borra (retirar con fecha, sin borrado), y el runtime no tiene DELETE sobre la tabla.
/// </summary>
public interface IAjusteRequisitoContratoRepository
{
    /// <summary>El ajuste del Tenant actual, con tracking.</summary>
    Task<AjusteRequisitoContrato?> ObtenerPorIdAsync(Guid id, CancellationToken cancellationToken = default);

    Task<bool> RebajaAlProrrogarAsync(ContratoAcceso contrato, AjusteRequisitoContrato ajuste, CancellationToken ct);

    void Agregar(AjusteRequisitoContrato ajuste);
}
