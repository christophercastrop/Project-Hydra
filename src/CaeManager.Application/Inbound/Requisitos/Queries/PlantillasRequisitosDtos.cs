using CaeManager.Application.Common;
using CaeManager.Domain.Inbound.CatalogoBase;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Inbound.Requisitos;
using CaeManager.Domain.Trabajadores;

namespace CaeManager.Application.Inbound.Requisitos.Queries;

/// <param name="ReferenciaId">La Actividad, el riesgo, el Centro o la Empresa Cliente empresarial, según <paramref name="Tipo"/>.</param>
public record PlantillaRequisitosResumenDto(
    Guid Id, TipoPlantillaRequisitos Tipo, Guid ReferenciaId, bool Activa, int RequisitosActivos, Guid Version);

public record PaginaPlantillasRequisitos(
    IReadOnlyList<PlantillaRequisitosResumenDto> Elementos, int TotalElementos, int Pagina, int TamanoPagina,
    AltasPlantillasRequisitos? Altas = null)
    : ResultadoPaginado<PlantillaRequisitosResumenDto>(Elementos, TotalElementos, Pagina, TamanoPagina);

/// <summary>Opciones de alta entre las referencias visibles. Un conjunto nulo no restringe el selector.</summary>
public record AltasPlantillasRequisitos(
    bool PorActividadORiesgo, IReadOnlySet<Guid>? Centros, IReadOnlySet<Guid>? ClientesEmpresariales);

public record PlantillaRequisitosDto(
    Guid Id, TipoPlantillaRequisitos Tipo, Guid ReferenciaId, bool Activa, Guid Version, IReadOnlyList<RequisitoPlantillaDto> Requisitos,
    bool PuedeEditar);

/// <param name="ToleranciaDias">La fijada. La que cuenta para decidir es <see cref="RequisitoPlantilla.ToleranciaEfectiva"/> (R-6).</param>
public record RequisitoPlantillaDto(
    Guid Id,
    Guid TipoDocumentoId,
    Guid? RequisitoBaseId,
    EntidadRequisito Entidad,
    OrigenRequisito Origen,
    ModoVigenciaRequisito ModoVigencia,
    int? VigenciaMeses,
    int? ToleranciaDias,
    bool BloqueaAcceso,
    string? Criterio,
    // En un requisito de Trabajador solo viaja para que Editar requisito lo devuelva sin cambiarlo; en uno de Empresa contratista
    // la pantalla lo enseña y decide con él (la decisión del 2026-11-14 sobre el país de la Empresa).
    DestinatarioRequisito SePideA,
    TiposContratacion TiposContratacion,
    IReadOnlyList<string> Equivalencias,
    AmbitoDocumentoRequisito AmbitoDocumento,
    bool Activo)
{
    /// <summary>Nivel de la exigencia de origen: un requisito N1 no deja de bloquear el acceso, sea cual sea su origen.</summary>
    public NivelExigencia NivelOrigen { get; init; }

    public bool BloqueaPago { get; init; }
    public string? BaseNormativa { get; init; }
    public string? ReferenciaNormativa { get; init; }
    public int? MesesAtrasLiquidacionSombra { get; init; }
    public PerfilDocumentoOficial? PerfilLiquidacionSombra { get; init; }
}
