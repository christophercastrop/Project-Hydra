using CaeManager.Application.Inbound.ContratosAcceso;
using CaeManager.Domain.Inbound.Requisitos;
using CaeManager.Infrastructure.Operaciones;
using CaeManager.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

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

    public async Task<bool> BloquearAltaPropiaAsync(PlantillaRequisitos plantilla, bool conPrevia, CancellationToken cancellationToken)
    {
        if (dbContext.Database.CurrentTransaction?.GetDbTransaction().IsolationLevel != System.Data.IsolationLevel.ReadCommitted
            || System.Transactions.Transaction.Current is not null || dbContext.TenantPropietarioId != plantilla.TenantId)
            return false;

        await CatalogoIncorporacionCartera.BloquearCoberturaInboundAsync(dbContext, plantilla.TenantId, cancellationToken);
        // El alta del contrato y el alta del requisito toman la misma llave en sus disparadores.
        // El permiso de insertar revalidaciones no interviene en la creación de un requisito.
        _ = await RevalidacionInboundRepository.BloquearOrdenAltaAsync(dbContext, plantilla.TenantId, cancellationToken);
        if (!conPrevia)
            return true;

        var contratos = dbContext.ContratosAcceso.Where(c => c.TenantId == plantilla.TenantId);
        if (plantilla.CentroId is { } centro)
            contratos = contratos.Where(c => c.CentroId == centro);
        var ids = await contratos.Select(c => c.Id).ToArrayAsync(cancellationToken);
        return await RevalidacionInboundRepository.BloquearContratosAsync(
            dbContext, plantilla.TenantId, ids, cancellationToken, conEvidencias: true);
    }

    public async Task<bool> HayContratosAbiertosAsync(PlantillaRequisitos plantilla, DateOnly hoy, CancellationToken cancellationToken)
    {
        // La retirada no inserta revalidaciones. Solo comparte el bloqueo del orden de alta.
        _ = await RevalidacionInboundRepository.BloquearOrdenAltaAsync(dbContext, plantilla.TenantId, cancellationToken);
        if (plantilla.Tipo is TipoPlantillaRequisitos.PorActividad or TipoPlantillaRequisitos.PorRiesgo)
        {
            // Una Actividad o un riesgo pueden estar a punto de vincularse a cualquier contrato abierto.
            // Esperar al FOR SHARE de esos cambios antes de consultar los vínculos en otra sentencia.
            var ids = await ContratosDePlantilla.AbiertosDelTenant(dbContext, hoy).Select(c => c.Id).ToArrayAsync(cancellationToken);
            if (ids.Length > 0 && !await RevalidacionInboundRepository.BloquearContratosAsync(
                    dbContext, plantilla.TenantId, ids, cancellationToken))
                return true;
        }
        return await ContratosDePlantilla.Abiertos(dbContext, plantilla, hoy).AnyAsync(cancellationToken);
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
