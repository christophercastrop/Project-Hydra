using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.CatalogoBase;

namespace CaeManager.Domain.Inbound.ContratosAcceso;

/// <summary>
/// Un riesgo del catálogo cerrado de Plataforma (<see cref="RiesgoCatalogo"/>, CA-4) en un contrato de acceso del Tenant
/// TCE. Se propone (la IA desde la evaluación de riesgos de la Empresa contratista, o una persona) y no cuenta hasta que el
/// Gestor CAE del Tenant TCE lo valida (art. 24.2 LPRL): solo los validados suman requisitos de sus plantillas por riesgo,
/// y eso lo resuelve B-15b.
///
/// <para>
/// <b>Invariantes.</b> Un riesgo retirado del catálogo no se propone. Validar deja quién y cuándo, y es idempotente: validar
/// uno ya validado no cambia nada. La base repite «quién y cuándo si y solo si validado» con un CHECK, y un mismo riesgo no
/// está dos veces en un contrato (índice único). Descartar una propuesta no está fijado: hoy no hay estado para ello.
/// </para>
/// </summary>
public sealed class RiesgoContrato : EntidadBase
{
    public Guid ContratoAccesoId { get; private set; }

    /// <summary>El riesgo del catálogo base, global.</summary>
    public Guid RiesgoId { get; private set; }

    /// <summary>Si el Gestor CAE del Tenant TCE lo validó. Solo entonces cuenta.</summary>
    public bool Validado { get; private set; }

    public Guid? ValidadoPorUsuarioId { get; private set; }

    public DateTime? ValidadoEnUtc { get; private set; }

    /// <summary>Quién lo propuso; cuándo es <see cref="EntidadBase.CreadoEnUtc"/>.</summary>
    public Guid PropuestoPorUsuarioId { get; private set; }

    private RiesgoContrato()
    {
    }

    public static RiesgoContrato Proponer(Guid contratoAccesoId, RiesgoCatalogo riesgo, Guid propuestoPorUsuarioId)
    {
        ArgumentNullException.ThrowIfNull(riesgo);
        if (contratoAccesoId == Guid.Empty)
            throw new ArgumentException("El riesgo se propone en un contrato de acceso.", nameof(contratoAccesoId));
        if (propuestoPorUsuarioId == Guid.Empty)
            throw new ArgumentException("Falta quién propone el riesgo.", nameof(propuestoPorUsuarioId));
        if (!riesgo.Activo)
            throw new InvalidOperationException("Un riesgo retirado del catálogo base no se propone.");

        return new RiesgoContrato
        {
            ContratoAccesoId = contratoAccesoId,
            RiesgoId = riesgo.Id,
            PropuestoPorUsuarioId = propuestoPorUsuarioId,
        };
    }

    /// <summary>
    /// El Gestor CAE del Tenant TCE lo valida. Devuelve false, sin tocar nada, si ya estaba validado: conserva quién y cuándo
    /// lo validó la primera vez.
    /// </summary>
    public bool Validar(Guid usuarioId, DateTime ahoraUtc)
    {
        if (usuarioId == Guid.Empty)
            throw new ArgumentException("Falta quién valida el riesgo.", nameof(usuarioId));
        if (Validado)
            return false;

        Validado = true;
        ValidadoPorUsuarioId = usuarioId;
        ValidadoEnUtc = ahoraUtc;
        return true;
    }
}
