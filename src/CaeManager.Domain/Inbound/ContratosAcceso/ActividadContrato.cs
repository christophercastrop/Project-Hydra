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
/// la aptitud Inbound los pasa a <see cref="Requisitos.ResolucionRequisitosPorCapas"/>.
/// </para>
///
/// <para>
/// <b>Retirar con fecha, sin borrado (B15b-5, decisión del 2026-12-05).</b> Una Actividad vale en el contrato de
/// <see cref="VigenteDesde"/> (nulo: desde el inicio del contrato) a <see cref="VigenteHasta"/>, los dos inclusivos. Se quita
/// cerrándola (<see cref="CerradaEnUtc"/>, <see cref="CerradaPorUsuarioId"/> y <see cref="MotivoCierre"/>, siempre juntos); cerrada
/// sin fin es una Actividad anulada, que no vale ningún día. La migración <c>RetirarConFechaAjustesYActividadesContrato</c> lo
/// impone en la base: el cierre se escribe una sola vez, un fin exige cierre, y la misma Actividad no vale dos veces el mismo día
/// en un contrato (restricción de exclusión sobre el periodo que no cuenta las anuladas). La fecha con que se cierra (D-2) no la
/// fija la base: la decide el Command. Estas propiedades aún no tienen comportamiento en el dominio, y la resolución en C# aún
/// no filtra por ellas.
/// </para>
/// </summary>
public sealed class ActividadContrato : EntidadBase
{
    public const int LongitudMaximaMotivoCierre = 500;

    public Guid ContratoAccesoId { get; private set; }

    /// <summary>La Actividad del catálogo base (<see cref="ActividadCatalogo"/>), global.</summary>
    public Guid ActividadId { get; private set; }

    /// <summary>Quién la añadió al contrato; cuándo es <see cref="EntidadBase.CreadoEnUtc"/>.</summary>
    public Guid AnadidaPorUsuarioId { get; private set; }

    /// <summary>Primer día en que vale en el contrato, o nulo si vale desde el inicio del contrato.</summary>
    public DateOnly? VigenteDesde { get; private set; }

    /// <summary>Último día en que vale, o nulo si no tiene fin. Solo una Actividad cerrada tiene fin.</summary>
    public DateOnly? VigenteHasta { get; private set; }

    /// <summary>Cuándo se cerró; nulo si sigue abierta.</summary>
    public DateTime? CerradaEnUtc { get; private set; }

    /// <summary>Quién la cerró; nulo si sigue abierta.</summary>
    public Guid? CerradaPorUsuarioId { get; private set; }

    /// <summary>Por qué se cerró; nulo si sigue abierta.</summary>
    public string? MotivoCierre { get; private set; }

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
