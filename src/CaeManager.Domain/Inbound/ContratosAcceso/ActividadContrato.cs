using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.CatalogoBase;

namespace CaeManager.Domain.Inbound.ContratosAcceso;

/// <summary>
/// Una Actividad del catálogo base de Plataforma que se realiza en un contrato de acceso del Tenant TCE (Q-5: un contrato
/// puede tener varias, y los requisitos de sus plantillas por Actividad se suman). Vive en el Tenant TCE, Tenant propietario
/// del contrato; la Actividad es del catálogo global, sin Tenant.
///
/// <para>
/// <b>Capa del contrato (B-15b).</b> Los requisitos de las plantillas por Actividad de cada Actividad del contrato le alcanzan:
/// la aptitud Inbound los pasa a <see cref="Requisitos.ResolucionRequisitosPorCapas"/>. La base impide la misma Actividad dos veces en un contrato (índice único). Cómo se
/// quita una Actividad de un contrato no está fijado: el runtime no tiene ni UPDATE ni DELETE sobre la tabla.
/// </para>
/// </summary>
public sealed class ActividadContrato : EntidadBase
{
    public Guid ContratoAccesoId { get; private set; }

    /// <summary>La Actividad del catálogo base (<see cref="ActividadCatalogo"/>), global.</summary>
    public Guid ActividadId { get; private set; }

    /// <summary>Quién la añadió al contrato; cuándo es <see cref="EntidadBase.CreadoEnUtc"/>.</summary>
    public Guid AnadidaPorUsuarioId { get; private set; }

    private ActividadContrato()
    {
    }

    /// <summary>
    /// Si la Actividad admite añadirse a un contrato: solo una activa del catálogo base, una retirada no. La única definición: la
    /// usan <see cref="Anadir"/> y quien comprueba una Actividad antes de que exista el contrato (el simulador «qué se le pedirá»,
    /// IN-08).
    /// </summary>
    public static bool PuedeAnadirse(ActividadCatalogo actividad)
    {
        ArgumentNullException.ThrowIfNull(actividad);
        return actividad.Activa;
    }

    public static ActividadContrato Anadir(Guid contratoAccesoId, ActividadCatalogo actividad, Guid anadidaPorUsuarioId)
    {
        ArgumentNullException.ThrowIfNull(actividad);
        if (contratoAccesoId == Guid.Empty)
            throw new ArgumentException("La Actividad se añade a un contrato de acceso.", nameof(contratoAccesoId));
        if (anadidaPorUsuarioId == Guid.Empty)
            throw new ArgumentException("Falta quién añade la Actividad.", nameof(anadidaPorUsuarioId));
        if (!PuedeAnadirse(actividad))
            throw new InvalidOperationException("Una Actividad retirada del catálogo base no se añade a un contrato.");

        return new ActividadContrato
        {
            ContratoAccesoId = contratoAccesoId,
            ActividadId = actividad.Id,
            AnadidaPorUsuarioId = anadidaPorUsuarioId,
        };
    }
}
