using CaeManager.Application.Common;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Domain.Inbound.Requisitos;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Inbound.Requisitos.Queries;

public record EquivalenciaDocumentalDto(
    Guid Id, Guid TipoDocumentoId, Guid Version, bool TipoRequisitoArchivado = false, bool TipoEquivalenteArchivado = false)
{
    public bool SinEfectoPorTipoArchivado => TipoRequisitoArchivado || TipoEquivalenteArchivado;
}

public record EquivalenciasDocumentalesDto(
    IReadOnlyList<EquivalenciaDocumentalDto> Activas, bool PuedeEditar, bool AdmiteAlta, bool TipoRequisitoArchivado = false);

/// <summary>Equivalencias activas de un requisito. Nula si el requisito no existe o su plantilla no es visible.</summary>
[AreaDelEncargo("TiposDocumento")]
public record ObtenerEquivalenciasDocumentalesQuery(Guid RequisitoId) : IRequest<EquivalenciasDocumentalesDto?>;

public class ObtenerEquivalenciasDocumentalesQueryHandler(
    IPlantillasRequisitosQueryContext contexto, IAlcanceDatosService alcanceDatos, IAutorizacionInbound autorizacionInbound)
    : IRequestHandler<ObtenerEquivalenciasDocumentalesQuery, EquivalenciasDocumentalesDto?>
{
    public async Task<EquivalenciasDocumentalesDto?> Handle(ObtenerEquivalenciasDocumentalesQuery request, CancellationToken cancellationToken)
    {
        if (!await autorizacionInbound.TieneAsync(CapacidadInbound.LeerInbound, cancellationToken))
            return null;

        var filtro = await PlantillaRequisitosAutorizacion.FiltroDeLecturaAsync(alcanceDatos, cancellationToken);
        if (filtro is null)
            return null;

        var archivados = contexto.TiposDocumentoArchivadosIds;
        var visible = await (
            from p in PlantillaRequisitosAutorizacion.AplicarA(contexto.PlantillasRequisitos, filtro)
            join r in contexto.RequisitosPlantilla on p.Id equals r.PlantillaId
            where r.Id == request.RequisitoId && p.Tipo != TipoPlantillaRequisitos.PorPuesto
            let tipoRequisitoArchivado = archivados.Contains(r.TipoDocumentoId)
            select new
            {
                Plantilla = p,
                Requisito = r,
                TipoRequisitoArchivado = tipoRequisitoArchivado,
                // Aunque ya no acredite, la equivalencia sigue activa y se puede retirar.
                Activas = contexto.EquivalenciasDocumentales
                    .Where(e => e.RequisitoId == r.Id && e.Activa)
                    .OrderBy(e => e.Id)
                    .Select(e => new EquivalenciaDocumentalDto(e.Id, e.TipoDocumentoId, e.Version,
                        tipoRequisitoArchivado, archivados.Contains(e.TipoDocumentoId)))
                    .ToList()
            }).FirstOrDefaultAsync(cancellationToken);
        if (visible is null)
            return null;

        // El panel solo edita requisitos activos de plantillas activas. Un ascenso a N1 impide nuevas altas.
        var puedeEditar = visible.Plantilla.Activa && visible.Requisito.Activo
            && await autorizacionInbound.TieneAsync(CapacidadInbound.GestionarInbound, cancellationToken)
            && await PlantillaRequisitosAutorizacion.PuedeEscribirAsync(visible.Plantilla, alcanceDatos, cancellationToken);
        var admiteAlta = puedeEditar && !visible.TipoRequisitoArchivado && EquivalenciaDocumental.AdmiteEquivalencias(visible.Requisito);
        return new(visible.Activas, puedeEditar, admiteAlta, visible.TipoRequisitoArchivado);
    }
}
