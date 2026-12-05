namespace CaeManager.Domain.Inbound.Requisitos;

/// <summary>
/// Sin <c>Eliminar</c>: un «No aplica» se retira editándolo con fin hoy (D-23), y el runtime no tiene DELETE sobre
/// <c>ExcepcionesRequisito</c>.
/// </summary>
public interface IExcepcionRequisitoRepository
{
    /// <summary>El «No aplica» del Tenant actual, con tracking, o nulo si no existe.</summary>
    Task<ExcepcionRequisito?> ObtenerPorIdAsync(Guid id, CancellationToken cancellationToken = default);

    void Agregar(ExcepcionRequisito excepcion);
}
