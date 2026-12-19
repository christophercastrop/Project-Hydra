using CaeManager.Domain.Inbound.Requisitos;

namespace CaeManager.Application.Inbound.Requisitos;

/// <summary>
/// Lectura de las plantillas de requisitos del Tenant actual (B-14), sin tracking, con los «No aplica» de sus contratos y las
/// equivalencias entre documentos (ola 1) que usa la resolución por capas (B-15). El filtro global de Tenant y la RLS acotan
/// las filas; la cartera la aplica cada query.
/// </summary>
public interface IPlantillasRequisitosQueryContext
{
    IQueryable<PlantillaRequisitos> PlantillasRequisitos { get; }
    IQueryable<RequisitoPlantilla> RequisitosPlantilla { get; }
    IQueryable<ExcepcionRequisito> ExcepcionesRequisito { get; }
    IQueryable<EquivalenciaDocumental> EquivalenciasDocumentales { get; }
    IQueryable<Guid> TiposDocumentoArchivadosIds { get; }

    /// <summary>Ajustes por contrato y requisito (capa 5, B-15-esquema). Los lee la resolución por capas de la aptitud Inbound (B-15b).</summary>
    IQueryable<AjusteRequisitoContrato> AjustesRequisitoContrato { get; }
    IQueryable<Domain.Inbound.EvidenciasInbound.RevalidacionRequisitoInbound> RevalidacionesRequisito { get; }
}
