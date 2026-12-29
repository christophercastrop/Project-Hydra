using CaeManager.Domain.Inbound.CatalogoBase;
using CaeManager.Domain.Inbound.Requisitos;
using CaeManager.Domain.Trabajadores;

namespace CaeManager.Application.Inbound.ContratosAcceso.Queries.ObtenerRequisitosNoAplicaContrato;

/// <summary>
/// Los requisitos de un contrato de acceso del Tenant TCE con su «No aplica» vigente (B-11, lectura de B-16).
/// </summary>
/// <param name="ContratoCerrado">
/// Finalizado, Cancelado o Rechazado: Marcar y Editar lo rechazan (<c>NoAplicaRequisitoErrores.ContratoCerrado</c>), así que la
/// pantalla solo lo enseña.
/// </param>
/// <param name="Hoy">El día de negocio de Europe/Madrid con el que se decidió qué «No aplica» está vigente.</param>
public sealed record RequisitosNoAplicaContratoDto(
    Guid ContratoAccesoId, bool ContratoCerrado, DateOnly Hoy, IReadOnlyList<RequisitoNoAplicaContratoDto> Requisitos)
{
    public DateOnly FechaInicio { get; init; }
    public DateOnly? FechaFin { get; init; }
    // Las inclusiones añaden un nivel propio. No son requisitos de plantilla sobre los que marcar «No aplica».
    public IReadOnlyList<InclusionContratoDto> Inclusiones { get; init; } = [];
}

public sealed record InclusionContratoDto(
    Guid TipoDocumentoId, string TipoDocumentoNombre, EntidadRequisito Entidad, AjusteContratoDto Ajuste)
{
    public bool TipoArchivado { get; init; }
    public bool AdmiteTolerancia { get; init; }
    public NivelContratoDto? NivelHoy { get; init; }
}

public sealed record AjusteContratoDto(
    Guid AjusteId, Guid Version, DateOnly VigenteDesde, DateOnly? VigenteHasta, string Motivo,
    ValoresModificadosRequisito? Valores, AtributosInclusionRequisito? Atributos);

/// <summary>El nivel de esta fila hoy, sin un sujeto concreto. El recuento y el bloqueo conjunto son nulos
/// salvo que el ámbito efectivo de quien lee abarque todo el Tenant.</summary>
public sealed record NivelContratoDto(
    IReadOnlyList<VigenciaNivel> Vigencias, int ToleranciaDias, bool BloqueaAcceso, int? CubreNiveles, bool? BloqueaAccesoConjunto);

/// <summary>
/// Un requisito de plantilla que alcanza al contrato, por la capa de la que sale. Un mismo tipo de documento puede salir en
/// varias filas, una por capa que lo pide («Cubre N niveles»): el «No aplica» se marca sobre el requisito de una capa
/// (<see cref="RequisitoId"/>), no sobre el tipo.
/// </summary>
/// <param name="Capa">La plantilla de la que sale: del Centro, de exigencias del Cliente empresarial, de una Actividad o de un riesgo.</param>
/// <param name="TiposContratacion">Los tipos de contratación a los que se aplica el requisito. NivelHoy se resuelve sin un Trabajador concreto.</param>
/// <param name="AdmiteNoAplica">
/// Falso en un N1 (Q-9): el dominio y la base lo rechazan. Es la única regla que el servidor aplica sobre el requisito.
/// </param>
/// <param name="NoAplica">
/// Los «No aplica» vigentes hoy de este requisito en el contrato: como mucho uno para todo el contrato y uno por sujeto concreto
/// (Q12). Uno con fin hoy (retirado hoy, D-23) sigue vigente hasta mañana y sale. Vacío si no tiene ninguno.
/// </param>
public sealed record RequisitoNoAplicaContratoDto(
    Guid RequisitoId,
    Guid PlantillaId,
    TipoPlantillaRequisitos Capa,
    Guid TipoDocumentoId,
    string TipoDocumentoNombre,
    EntidadRequisito Entidad,
    TiposContratacion TiposContratacion,
    OrigenRequisito Origen,
    NivelExigencia NivelOrigen,
    bool BloqueaAcceso,
    bool AdmiteNoAplica,
    IReadOnlyList<NoAplicaVigenteDto> NoAplica)
{
    /// <summary>
    /// La Actividad o el riesgo de los que sale la plantilla: un contrato puede tener varios y pedir por cada uno el mismo tipo de
    /// documento. Nulo en las demás capas, de las que un contrato solo tiene una, o si el catálogo ya no lo trae.
    /// </summary>
    public string? CapaNombre { get; init; }
    /// <summary>Identifica la misma Actividad en ambas pestañas, incluso si se retiró del catálogo.</summary>
    public Guid? ActividadId { get; init; }
    /// <summary>Falló la lectura del catálogo. La ausencia de nombre no demuestra que se haya retirado la Actividad.</summary>
    public bool ActividadSinIdentificar { get; init; }
    public IReadOnlyList<AjusteContratoDto> Ajustes { get; init; } = [];
    public bool ExcluidoPorPais { get; init; }
    /// <summary>Lo pide una Actividad que hoy no cuenta en el contrato: admite ajustes y «No aplica», pero hoy no se exige.</summary>
    public bool SinActividadHoy { get; init; }
    public NivelContratoDto? NivelHoy { get; init; }
    public ModoVigenciaRequisito? ModoPlantilla { get; init; }
    public int? MesesPlantilla { get; init; }
    public int? ToleranciaPlantilla { get; init; }
    public bool AdmiteTolerancia { get; init; }
}

/// <summary>
/// Un «No aplica» vigente, con todo lo que <c>EditarNoAplicaRequisitoCommand</c> sustituye (motivo, quién lo autoriza, el
/// documento de respaldo y el fin) y su <see cref="Version"/> para la concurrencia optimista.
/// </summary>
/// <param name="SujetoId">
/// Nulo: todo el contrato (o la Empresa contratista en un requisito de Empresa). Si no, un Trabajador o un vehículo o máquina,
/// según la <see cref="RequisitoNoAplicaContratoDto.Entidad"/> del requisito. Esta lectura no trae el nombre del Trabajador.
/// El selector de altas lo obtiene al consultar las asignaciones visibles del contrato.
/// </param>
/// <param name="VigenteDesde">Desde que se marca (Q11; DL 2026-11-25): editar no lo cambia.</param>
/// <param name="VigenteHasta">Último día en que vale, o nulo si es permanente.</param>
/// <param name="DocumentoRespaldoTipoNombre">
/// El tipo del Documento de respaldo registrado, resuelto por Id aunque después se haya sustituido; nulo si ya no se lee
/// (eliminado). No depende de que el Documento siga siendo elegible ni de que el contrato siga abierto.
/// </param>
public sealed record NoAplicaVigenteDto(
    Guid ExcepcionId,
    Guid Version,
    Guid? SujetoId,
    string Motivo,
    string AutorizadoPorNombre,
    string? AutorizadoPorCargo,
    Guid? DocumentoRespaldoId,
    DateOnly VigenteDesde,
    DateOnly? VigenteHasta,
    string? DocumentoRespaldoTipoNombre = null);
