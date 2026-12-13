using CaeManager.Domain.Inbound.CatalogoBase;

namespace CaeManager.Domain.Inbound.Requisitos;

/// <summary>
/// IN-50. Reglas de una excepción «No aplica» sobre un requisito:
/// <list type="bullet">
/// <item>para un Trabajador concreto se exige su asignación al marcar (Q-9);</item>
/// <item>lleva un motivo (Q10) y un documento de respaldo obligatorio (D-23);</item>
/// <item>vale solo desde que se marca: ni fecha pasada ni programada a futuro (Q11);</item>
/// <item>no puede haber dos activas sobre el mismo requisito y el mismo <see cref="SujetoNoAplica"/> (Q12);</item>
/// <item>nunca recae en un requisito de nivel N1, aunque el nivel provenga de la base adoptada (plan B-16).</item>
/// </list>
/// «Nunca N1» es la guarda completa: DECISION_LOG 2026-11-26 fija que el «No aplica» solo está prohibido en los requisitos legales
/// (N1) y que los preventivos lo admiten. El front, que hoy lo bloquea también en «Preventivo»
/// (ModeloConfiguracionInbound.AdmiteNoAplica), se alinea con esta regla cuando se descongele.
/// </summary>
// B-16 la consume en MarcarNoAplicaRequisitoCommand (Q11 y Q12 sobre los vigentes del contrato), y la base impide además dos vigentes
// creados a la vez con la exclusión por periodo EX_ExcepcionesRequisito_UnNoAplicaVigente (migración ExcluyeDosNoAplicaVigentes).
// La clave (requisito + sujeto) no lleva el contrato: B-16 la aplica por contrato de acceso, como fijan la tarjeta 19 y la entrada del mismo día que lleva el «No aplica» a la fila del requisito (DECISION_LOG 2026-11-13,
// «desde los requerimientos del contrato de acceso»), con el contrato como sujeto cuando no hay uno concreto. Un «No aplica» para todo el
// Tenant TCE o para una Empresa contratista concreta dentro de un contrato con varias no está decidido y B-16 no lo ofrece.
public static class ReglaNoAplicaRequisito
{
    public const int LongitudMaximaDescripcion = 2000;

    /// <summary>Q-9. Solo al marcar. Los vehículos y las máquinas aún carecen de modelo de asignación.</summary>
    public static bool ExigeAsignacionAlMarcar(EntidadRequisito entidad, Guid? sujetoId) =>
        entidad == EntidadRequisito.Trabajador && sujetoId.HasValue;

    public static bool AdmiteNoAplica(RequisitoPlantilla requisito)
    {
        ArgumentNullException.ThrowIfNull(requisito);
        return requisito.NivelOrigen != NivelExigencia.N1;
    }

    /// <summary>La descripción recortada; vacía, de blancos o demasiado larga no vale.</summary>
    public static string ValidarDescripcion(string? descripcion)
    {
        var texto = descripcion?.Trim();
        if (string.IsNullOrEmpty(texto))
            throw new ArgumentException("Un «No aplica» lleva una descripción.", nameof(descripcion));
        if (texto.Length > LongitudMaximaDescripcion)
            throw new ArgumentException($"La descripción tiene como máximo {LongitudMaximaDescripcion} caracteres.", nameof(descripcion));
        return texto;
    }

    /// <summary>El «No aplica» vale solo desde hoy (Q11): cualquier otra fecha de inicio se rechaza.</summary>
    public static DateOnly ValidarDesde(DateOnly desde, DateOnly hoy)
    {
        if (desde != hoy)
            throw new ArgumentException("Un «No aplica» vale solo desde hoy: no se marca con fecha pasada ni futura.", nameof(desde));
        return desde;
    }

    /// <summary>
    /// Q12: ya hay un «No aplica» activo sobre ese requisito y ese sujeto. El sujeto se compara por tipo y por id: el de la Empresa
    /// contratista A no choca con el de la Empresa contratista B, ni el de un contrato de acceso con el de otro, ni el de una
    /// Empresa contratista con el de un Trabajador. <paramref name="activos"/> son solo los no retirados: quien llama no pasa los
    /// retirados, o el requisito quedaría bloqueado para siempre.
    /// </summary>
    public static bool HayDuplicadoActivo(
        IEnumerable<(Guid RequisitoId, SujetoNoAplica Sujeto)> activos, Guid requisitoId, SujetoNoAplica sujeto)
    {
        ArgumentNullException.ThrowIfNull(activos);
        if (sujeto == default)
            throw new ArgumentException("El sujeto de un «No aplica» lleva tipo e id.", nameof(sujeto));
        return activos.Any(a => a.RequisitoId == requisitoId && a.Sujeto == sujeto);
    }
}

/// <summary>Sobre qué recae un «No aplica» (DECISION_LOG Q-9 y Q12).</summary>
public enum TipoSujetoNoAplica
{
    /// <summary>Todo un contrato de acceso.</summary>
    ContratoAcceso = 1,
    /// <summary>Una Empresa contratista concreta.</summary>
    EmpresaContratista = 2,
    /// <summary>Un Trabajador concreto.</summary>
    Trabajador = 3,
    /// <summary>Un vehículo o una máquina (la maquinaria es un atributo del vehículo, D-22).</summary>
    VehiculoOMaquina = 4,
}

/// <summary>
/// La clave del sujeto de un «No aplica»: el tipo y el id de la entidad sobre la que recae. Nunca nula ni con id vacío, para
/// que dos sujetos distintos no compartan clave.
/// </summary>
public readonly record struct SujetoNoAplica
{
    public TipoSujetoNoAplica Tipo { get; }
    public Guid Id { get; }

    public SujetoNoAplica(TipoSujetoNoAplica tipo, Guid id)
    {
        if (!Enum.IsDefined(tipo))
            throw new ArgumentOutOfRangeException(nameof(tipo), tipo, "Tipo de sujeto de «No aplica» desconocido.");
        if (id == Guid.Empty)
            throw new ArgumentException("El sujeto de un «No aplica» lleva el id de su entidad.", nameof(id));
        Tipo = tipo;
        Id = id;
    }

    public static SujetoNoAplica DeContratoAcceso(Guid contratoAccesoId) => new(TipoSujetoNoAplica.ContratoAcceso, contratoAccesoId);
    public static SujetoNoAplica DeEmpresaContratista(Guid empresaContratistaId) => new(TipoSujetoNoAplica.EmpresaContratista, empresaContratistaId);
    public static SujetoNoAplica DeTrabajador(Guid trabajadorId) => new(TipoSujetoNoAplica.Trabajador, trabajadorId);
    public static SujetoNoAplica DeVehiculoOMaquina(Guid vehiculoId) => new(TipoSujetoNoAplica.VehiculoOMaquina, vehiculoId);
}
