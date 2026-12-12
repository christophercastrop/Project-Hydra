using CaeManager.Application.Common;
using CaeManager.Application.Inbound.Requisitos;
using CaeManager.Domain.Inbound.ContratosAcceso;
using CaeManager.Domain.Inbound.Requisitos;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Inbound.ContratosAcceso;

/// <summary>
/// Los requisitos sobre los que se puede marcar «No aplica» en un contrato de acceso (B-16) y que enseña su lectura (B-11): los
/// activos de una plantilla que quien llama ve, con el criterio de las lecturas de plantillas
/// (<see cref="PlantillaRequisitosAutorizacion"/>), y que alcanza al contrato (<see cref="PlantillasQueAlcanzanContrato"/>).
/// Es una sola definición para que la lectura no ofrezca un requisito que Marcar rechazaría, ni Marcar admita uno que la
/// lectura no enseña. No comprueba que el contrato se vea: quien llama ya lo hizo con <see cref="ContratoAccesoAutorizacion"/>.
/// Incluye los de cualquier Entidad (también vehículo o máquina) y los N1, que el dominio rechaza al marcar (Q-9).
/// </summary>
internal static class RequisitosNoAplicaDelContrato
{
    /// <summary>
    /// Las plantillas visibles que alcanzan a <paramref name="contrato"/>, o nulo si quien llama no opera desde el lado de gestión
    /// del Tenant TCE (no ve ninguna plantilla).
    /// </summary>
    public static async Task<IQueryable<PlantillaRequisitos>?> PlantillasAsync(
        ContratoAcceso contrato, IAlcanceDatosService alcanceDatos, IPlantillasRequisitosQueryContext plantillasContext,
        IContratosAccesoQueryContext contratosContext, CancellationToken cancellationToken)
    {
        if (await PlantillaRequisitosAutorizacion.FiltroDeLecturaAsync(alcanceDatos, cancellationToken) is not { } filtro)
            return null;

        return await PlantillasQueAlcanzanContrato.FiltrarAsync(
            PlantillaRequisitosAutorizacion.AplicarA(plantillasContext.PlantillasRequisitos, filtro), contratosContext, contrato,
            cancellationToken);
    }

    /// <summary>Los requisitos activos de <paramref name="plantillas"/> (las que da <see cref="PlantillasAsync"/>).</summary>
    public static IQueryable<RequisitoPlantilla> Requisitos(
        IQueryable<PlantillaRequisitos> plantillas, IPlantillasRequisitosQueryContext plantillasContext) =>
        plantillasContext.RequisitosPlantilla.AsNoTracking()
            .Where(r => r.Activo && plantillas.Any(p => p.Id == r.PlantillaId));
}
