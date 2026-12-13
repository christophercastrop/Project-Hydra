using CaeManager.Domain.Inbound.Requisitos;
using CaeManager.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Infrastructure.Inbound.Persistence;

/// <summary>
/// Sin <c>Eliminar</c>: una plantilla y sus requisitos se retiran, no se borran, y el runtime no tiene DELETE sobre las
/// tablas.
/// </summary>
public class PlantillaRequisitosRepository(CaeManagerDbContext dbContext) : IPlantillaRequisitosRepository
{
    public async Task<PlantillaRequisitos?> ObtenerPorIdAsync(Guid id, CancellationToken cancellationToken = default)
    {
        var plantilla = await dbContext.ObtenerActualAsync(
            dbContext.PlantillasRequisitos.Where(p => p.Id == id), cancellationToken);
        // La versión es de la plantilla, pero una retirada cambia también el requisito ya rastreado.
        if (plantilla is not null)
            await dbContext.RecargarColeccionAsync(plantilla, p => p.Requisitos, cancellationToken);
        return plantilla;
    }

    public Task<bool> ExisteActivaAsync(TipoPlantillaRequisitos tipo, Guid referenciaId, CancellationToken cancellationToken = default)
    {
        var activas = dbContext.PlantillasRequisitos.Where(p => p.Activa);
        return tipo switch
        {
            TipoPlantillaRequisitos.PorPuesto => activas.AnyAsync(p => p.PuestoId == referenciaId, cancellationToken),
            TipoPlantillaRequisitos.PorActividad => activas.AnyAsync(p => p.ActividadId == referenciaId, cancellationToken),
            TipoPlantillaRequisitos.PorRiesgo => activas.AnyAsync(p => p.RiesgoId == referenciaId, cancellationToken),
            TipoPlantillaRequisitos.DeCentro => activas.AnyAsync(p => p.CentroId == referenciaId, cancellationToken),
            TipoPlantillaRequisitos.ExigenciasClienteEmpresarial =>
                activas.AnyAsync(p => p.ClienteEmpresarialId == referenciaId, cancellationToken),
            _ => throw new ArgumentOutOfRangeException(nameof(tipo), tipo, null),
        };
    }

    public void Agregar(PlantillaRequisitos plantilla) => dbContext.PlantillasRequisitos.Add(plantilla);
}
