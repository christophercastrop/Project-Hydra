namespace CaeManager.Domain.Inbound.ContratosAcceso;

/// <summary>
/// Las condiciones del contrato de acceso que fija el Tenant TCE (plan backend Inbound § 2.2, B-05): tipo (CA-10),
/// propia actividad (R-7), nivel máximo de subcontrata (0 a 5), límites de Trabajadores asignados y cupo de subcontratas.
///
/// <para>
/// Todo es opcional: null es «sin fijar» (los contratos anteriores a B-05 no tienen ninguna, y el alta agrupada que las
/// pide llega en B-06). En un cupo, null es «sin límite»; si hay algún cupo, el motivo es obligatorio (plan § 2.2). Qué
/// hace el sistema con el nivel (subcontrata de nivel ≤ máximo) entra con B-19.
/// </para>
///
/// <para>
/// <b>Límites de Trabajadores (Chris, 2026-12-23).</b> <see cref="CupoTrabajadores"/> es el máximo asignado de la Empresa
/// contratista y <see cref="CupoTrabajadoresSubcontratista"/> el de <b>cada</b> Empresa subcontratista. No hay límite del contrato
/// entero. Con el límite lleno el Trabajador se puede dar de alta, pero no asignar al Centro; no se puede superar.
/// </para>
/// </summary>
public sealed record CondicionesContratoAcceso
{
    /// <summary>
    /// Límite superior del nivel máximo de subcontrata que el Tenant TCE puede fijar en un contrato de acceso (DECISION_LOG
    /// 3585: el sistema admite hasta 5 niveles). El CHECK <c>CK_ContratosAcceso_NivelMaxSubcontrata</c> lo repite en la base.
    /// </summary>
    public const int NivelSubcontrataMaximo = 5;

    /// <summary>
    /// Nivel que el alta propone y que rige al dejar el máximo sin fijar.
    /// </summary>
    public const int NivelSubcontrataPorDefecto = 3;

    public const int LongitudMaximaMotivoCupo = 500;

    public static readonly CondicionesContratoAcceso SinFijar = new(null, null, null, null, null, null);

    public TipoContratoAcceso? Tipo { get; }
    public PropiaActividadContrato? PropiaActividad { get; }
    public int? NivelMaxSubcontrata { get; }
    public int NivelMaximoEfectivo => NivelMaxSubcontrata ?? NivelSubcontrataPorDefecto;
    public int? CupoTrabajadores { get; }
    public int? CupoSubcontratas { get; }
    public string? MotivoCupo { get; }

    /// <summary>Máximo de Trabajadores asignados de cada Empresa subcontratista; null es sin límite.</summary>
    public int? CupoTrabajadoresSubcontratista { get; }

    public CondicionesContratoAcceso(
        TipoContratoAcceso? tipo, PropiaActividadContrato? propiaActividad, int? nivelMaxSubcontrata,
        int? cupoTrabajadores, int? cupoSubcontratas, string? motivoCupo, int? cupoTrabajadoresSubcontratista = null)
    {
        if (tipo is { } t && !Enum.IsDefined(t))
            throw new ArgumentException("El tipo de contrato no es válido.", nameof(tipo));
        if (propiaActividad is { } p && !Enum.IsDefined(p))
            throw new ArgumentException("La respuesta de propia actividad no es válida.", nameof(propiaActividad));
        if (nivelMaxSubcontrata is < 0 or > NivelSubcontrataMaximo)
            throw new ArgumentException(
                $"El nivel máximo de subcontrata va de 0 a {NivelSubcontrataMaximo}.", nameof(nivelMaxSubcontrata));
        if (cupoTrabajadores is < 0)
            throw new ArgumentException("El límite de Trabajadores no puede ser negativo.", nameof(cupoTrabajadores));
        if (cupoSubcontratas is < 0)
            throw new ArgumentException("El límite de subcontratas no puede ser negativo.", nameof(cupoSubcontratas));

        if (cupoTrabajadoresSubcontratista is < 1)
            throw new ArgumentException(
                "El límite de Trabajadores por subcontratista tiene que ser mayor que cero.", nameof(cupoTrabajadoresSubcontratista));

        var motivo = string.IsNullOrWhiteSpace(motivoCupo) ? null : motivoCupo.Trim();
        if (motivo?.Length > LongitudMaximaMotivoCupo)
            throw new ArgumentException(
                $"El motivo del límite no puede superar {LongitudMaximaMotivoCupo} caracteres.", nameof(motivoCupo));
        var hayCupo = cupoTrabajadores is not null || cupoSubcontratas is not null || cupoTrabajadoresSubcontratista is not null;
        if (hayCupo && motivo is null)
            throw new ArgumentException("Si el contrato tiene algún límite, el motivo del límite es obligatorio.", nameof(motivoCupo));
        if (!hayCupo && motivo is not null)
            throw new ArgumentException("Sin límites no hay motivo del límite.", nameof(motivoCupo));

        Tipo = tipo;
        PropiaActividad = propiaActividad;
        NivelMaxSubcontrata = nivelMaxSubcontrata;
        CupoTrabajadores = cupoTrabajadores;
        CupoSubcontratas = cupoSubcontratas;
        MotivoCupo = motivo;
        CupoTrabajadoresSubcontratista = cupoTrabajadoresSubcontratista;
    }
}
