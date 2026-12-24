using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Common;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Domain.Inbound.Requisitos;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Inbound.Requisitos.Queries;

/// <summary>Una plantilla con todos sus requisitos, activos primero. Nula si no existe o no se ve.</summary>
[AreaDelEncargo("TiposDocumento")]
public record ObtenerPlantillaRequisitosPorIdQuery(Guid Id) : IRequest<PlantillaRequisitosDto?>;

public class ObtenerPlantillaRequisitosPorIdQueryHandler(IPlantillasRequisitosQueryContext contexto, IAlcanceDatosService alcanceDatos, IAutorizacionInbound autorizacionInbound)
    : IRequestHandler<ObtenerPlantillaRequisitosPorIdQuery, PlantillaRequisitosDto?>
{
    public async Task<PlantillaRequisitosDto?> Handle(ObtenerPlantillaRequisitosPorIdQuery request, CancellationToken cancellationToken)
    {
        if (!await autorizacionInbound.TieneAsync(CapacidadInbound.LeerInbound, cancellationToken))
            return null;

        var filtro = await PlantillaRequisitosAutorizacion.FiltroDeLecturaAsync(alcanceDatos, cancellationToken);
        if (filtro is null)
            return null;

        var plantilla = await PlantillaRequisitosAutorizacion.AplicarA(contexto.PlantillasRequisitos, filtro)
            .Include(p => p.Requisitos)
            .FirstOrDefaultAsync(p => p.Id == request.Id && p.Tipo != TipoPlantillaRequisitos.PorPuesto, cancellationToken);
        if (plantilla is null)
            return null;

        var requisitos = plantilla.Requisitos
            .OrderByDescending(r => r.Activo).ThenBy(r => r.Id)
            // La edición debe recibir el SePideA guardado incluso cuando el requisito es de Trabajador.
            .Select(r => new RequisitoPlantillaDto(
                r.Id, r.TipoDocumentoId, r.RequisitoBaseId, r.Entidad, r.Origen, r.ModoVigencia, r.VigenciaMeses, r.ToleranciaDias,
                r.BloqueaAcceso, r.Criterio, r.SePideA, r.TiposContratacion, r.Equivalencias, r.AmbitoDocumento, r.Activo)
            {
                NivelOrigen = r.NivelOrigen,
                BloqueaPago = r.BloqueaPago,
                BaseNormativa = r.BaseNormativa,
                ReferenciaNormativa = r.ReferenciaNormativa,
                MesesAtrasLiquidacionSombra = r.MesesAtrasLiquidacionSombra,
                PerfilLiquidacionSombra = r.PerfilLiquidacionSombra
            })
            .ToList();

        var puedeEditar = plantilla.Activa
            && await autorizacionInbound.TieneAsync(CapacidadInbound.GestionarInbound, cancellationToken)
            && await PlantillaRequisitosAutorizacion.PuedeEscribirAsync(plantilla, alcanceDatos, cancellationToken);
        return new PlantillaRequisitosDto(
            plantilla.Id, plantilla.Tipo, PlantillaRequisitosAutorizacion.ReferenciaDe(plantilla), plantilla.Activa,
            plantilla.Version, requisitos, puedeEditar);
    }
}
