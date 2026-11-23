namespace CaeManager.Domain.Inbound.AccesoFisico;

/// <summary>
/// La plantilla de credencial del Tenant activo (una por Tenant TCE). Sin <c>Eliminar</c>: el runtime no tiene DELETE sobre
/// la tabla; volver a la plantilla por omisión es guardar una sin campos opcionales.
/// </summary>
public interface IPlantillaCredencialRepository
{
    Task<PlantillaCredencial?> ObtenerAsync(CancellationToken cancellationToken = default);

    void Agregar(PlantillaCredencial plantilla);
}
