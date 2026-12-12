using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.CatalogoBase;

namespace CaeManager.Domain.Inbound.ContratosAcceso;

/// <summary>
/// Un riesgo del catálogo cerrado de Plataforma (<see cref="RiesgoCatalogo"/>, CA-4) en un contrato de acceso del Tenant
/// TCE. Se propone (la IA desde la evaluación de riesgos de la Empresa contratista, o una persona) y el Gestor CAE del
/// Tenant TCE lo valida o lo descarta (art. 24.2 LPRL; plan backend Inbound: Propuesto → Validado / Descartado). Solo los
/// validados suman requisitos de sus plantillas por riesgo (B-15b: la aptitud Inbound los pasa a
/// <see cref="Requisitos.ResolucionRequisitosPorCapas"/>); uno propuesto o descartado no suma.
///
/// <para>
/// <b>Invariantes.</b> Un riesgo retirado del catálogo no se propone. La opción «otro» del catálogo
/// (<see cref="RiesgoCatalogo.EsOtro"/>) lleva el texto del Tenant TCE en <see cref="DescripcionOtro"/>, que es dato del
/// contrato, y solo ella lo lleva. Validar y descartar dejan quién y cuándo, son idempotentes y se excluyen: uno decidido no
/// cambia de decisión. La base repite «quién y cuándo si y solo si decidido» y «nunca las dos decisiones» con CHECK; un
/// mismo riesgo del catálogo está una vez por contrato (índice único sobre los que no son «otro»), descartado incluido, para
/// que no se vuelva a proponer, y un «otro» no se repite con el mismo texto.
/// </para>
/// </summary>
public sealed class RiesgoContrato : EntidadBase
{
    public const int LongitudMaximaDescripcionOtro = ReglasCatalogoBase.LongitudMaximaNombre;

    public Guid ContratoAccesoId { get; private set; }

    /// <summary>El riesgo del catálogo base, global.</summary>
    public Guid RiesgoId { get; private set; }

    /// <summary>Qué riesgo es, cuando el del catálogo es la opción «otro»; nulo en cualquier otro.</summary>
    public string? DescripcionOtro { get; private set; }

    /// <summary>Si el Gestor CAE del Tenant TCE lo validó. Solo entonces cuenta.</summary>
    public bool Validado { get; private set; }

    public Guid? ValidadoPorUsuarioId { get; private set; }

    public DateTime? ValidadoEnUtc { get; private set; }

    /// <summary>Si el Gestor CAE del Tenant TCE lo descartó. No cuenta, y no se vuelve a proponer en el contrato.</summary>
    public bool Descartado { get; private set; }

    public Guid? DescartadoPorUsuarioId { get; private set; }

    public DateTime? DescartadoEnUtc { get; private set; }

    /// <summary>Quién lo propuso; cuándo es <see cref="EntidadBase.CreadoEnUtc"/>.</summary>
    public Guid PropuestoPorUsuarioId { get; private set; }

    private RiesgoContrato()
    {
    }

    /// <summary>
    /// Si el riesgo admite proponerse en un contrato: solo uno activo del catálogo base, uno retirado no. La única definición: la
    /// usan <see cref="Proponer"/> y quien comprueba un riesgo antes de que exista el contrato (el simulador «qué se le pedirá»,
    /// IN-08).
    /// </summary>
    public static bool PuedeProponerse(RiesgoCatalogo riesgo)
    {
        ArgumentNullException.ThrowIfNull(riesgo);
        return riesgo.Activo;
    }

    /// <param name="descripcionOtro">Obligatoria si y solo si <paramref name="riesgo"/> es la opción «otro».</param>
    public static RiesgoContrato Proponer(
        Guid contratoAccesoId, RiesgoCatalogo riesgo, Guid propuestoPorUsuarioId, string? descripcionOtro = null)
    {
        ArgumentNullException.ThrowIfNull(riesgo);
        if (contratoAccesoId == Guid.Empty)
            throw new ArgumentException("El riesgo se propone en un contrato de acceso.", nameof(contratoAccesoId));
        if (propuestoPorUsuarioId == Guid.Empty)
            throw new ArgumentException("Falta quién propone el riesgo.", nameof(propuestoPorUsuarioId));
        if (!PuedeProponerse(riesgo))
            throw new InvalidOperationException("Un riesgo retirado del catálogo base no se propone.");

        string? descripcion = null;
        if (riesgo.EsOtro)
        {
            if (string.IsNullOrWhiteSpace(descripcionOtro))
                throw new ArgumentException("El riesgo «otro» dice qué riesgo es.", nameof(descripcionOtro));
            descripcion = descripcionOtro.Trim();
            if (descripcion.Length > LongitudMaximaDescripcionOtro)
                throw new ArgumentException(
                    $"Como máximo {LongitudMaximaDescripcionOtro} caracteres en el riesgo «otro».", nameof(descripcionOtro));
        }
        else if (descripcionOtro is not null)
        {
            throw new ArgumentException("Solo el riesgo «otro» del catálogo lleva descripción.", nameof(descripcionOtro));
        }

        return new RiesgoContrato
        {
            ContratoAccesoId = contratoAccesoId,
            RiesgoId = riesgo.Id,
            DescripcionOtro = descripcion,
            PropuestoPorUsuarioId = propuestoPorUsuarioId,
        };
    }

    /// <summary>
    /// El Gestor CAE del Tenant TCE lo valida. Devuelve false, sin tocar nada, si ya estaba validado: conserva quién y cuándo
    /// lo validó la primera vez. Uno descartado no se valida.
    /// </summary>
    public bool Validar(Guid usuarioId, DateTime ahoraUtc)
    {
        ExigirDecisionValida(usuarioId, ahoraUtc);
        if (Validado)
            return false;
        if (Descartado)
            throw new InvalidOperationException("Un riesgo descartado no se valida.");

        Validado = true;
        ValidadoPorUsuarioId = usuarioId;
        ValidadoEnUtc = ahoraUtc;
        return true;
    }

    /// <summary>
    /// El Gestor CAE del Tenant TCE lo descarta. Devuelve false, sin tocar nada, si ya estaba descartado. Uno validado no se
    /// descarta.
    /// </summary>
    public bool Descartar(Guid usuarioId, DateTime ahoraUtc)
    {
        ExigirDecisionValida(usuarioId, ahoraUtc);
        if (Descartado)
            return false;
        if (Validado)
            throw new InvalidOperationException("Un riesgo validado no se descarta.");

        Descartado = true;
        DescartadoPorUsuarioId = usuarioId;
        DescartadoEnUtc = ahoraUtc;
        return true;
    }

    private static void ExigirDecisionValida(Guid usuarioId, DateTime ahoraUtc)
    {
        if (usuarioId == Guid.Empty)
            throw new ArgumentException("Falta quién decide sobre el riesgo.", nameof(usuarioId));
        if (ahoraUtc.Kind != DateTimeKind.Utc)
            throw new ArgumentException("El instante debe estar en UTC.", nameof(ahoraUtc));
    }
}
