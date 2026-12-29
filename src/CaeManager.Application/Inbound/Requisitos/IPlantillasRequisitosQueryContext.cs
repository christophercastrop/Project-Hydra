using CaeManager.Domain.Inbound.EvidenciasInbound;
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

    /// <summary>Solo las fechas necesarias para el corte de los requisitos específicos de estos contratos.</summary>
    /// <param name="contratos">Contratos con corte específico.</param>
    /// <param name="evidencias">En lecturas parciales, solo las evidencias del lote. Nulo para el contrato completo.</param>
    IQueryable<ValidacionMaterializadaInbound> ValidacionesMaterializadas(Guid[] contratos, Guid[]? evidencias = null);
}

public sealed record ValidacionMaterializadaInbound(Guid EvidenciaId, DateTime RegistradoEnUtc, DateTime MaterializadoEnUtc)
{
    public static IQueryable<ValidacionMaterializadaInbound> De(
        IQueryable<VeredictoInbound> veredictos, Guid[] contratos, Guid[]? evidencias = null)
    {
        if (evidencias is not null)
            veredictos = veredictos.Where(v => v.EvidenciaId.HasValue && evidencias.Contains(v.EvidenciaId.Value));
        return veredictos.Where(v => contratos.Contains(v.ContratoAccesoId)
                && v.Estado == EstadoVeredictoInbound.Materializado && v.Tipo == TipoVeredictoInbound.Validado)
            .Select(v => new ValidacionMaterializadaInbound(v.EvidenciaId!.Value, v.RegistradoEnUtc, v.MaterializadoEnUtc!.Value));
    }
}
