namespace CaeManager.Domain.Inbound.Requisitos;

public interface IPlantillaRequisitosRepository
{
    /// <summary>La plantilla del Tenant actual con todos sus requisitos, activos y retirados, con tracking.</summary>
    Task<PlantillaRequisitos?> ObtenerPorIdAsync(Guid id, CancellationToken cancellationToken = default);

    /// <summary>Retiene la cobertura Inbound y, si hay previa, las filas de los contratos que pueden cambiar el impacto.</summary>
    Task<bool> BloquearAltaPropiaAsync(PlantillaRequisitos plantilla, bool conPrevia, CancellationToken cancellationToken);

    /// <summary>Si ya hay una plantilla activa del Tenant actual para esa referencia (Actividad, riesgo, Centro o Cliente empresarial).</summary>
    Task<bool> ExisteActivaAsync(TipoPlantillaRequisitos tipo, Guid referenciaId, CancellationToken cancellationToken = default);

    /// <summary>Serializa la retirada con las altas y comprueba los contratos afectados dentro de la transacción.</summary>
    Task<bool> HayContratosAbiertosAsync(PlantillaRequisitos plantilla, DateOnly hoy, CancellationToken cancellationToken);

    void Agregar(PlantillaRequisitos plantilla);
}
