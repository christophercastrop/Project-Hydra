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
/// en un contrato (restricción de exclusión sobre el periodo que no cuenta las anuladas). La fecha con que se cierra (D-2,
/// decisión del 2026-12-05) no la fija la base sino el dominio: una Actividad se quita con último día de hoy o futuro, nunca
/// pasado (<see cref="Cerrar"/>), y solo se anula una que aún no ha empezado (<see cref="Anular"/>). Qué días vale lo dice
/// <see cref="EstaVigenteEn"/>; la selección de capas de la aptitud del Tenant TCE todavía lee todas las Actividades del contrato
/// (incremento L3 de B15b-5).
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
    /// usan <see cref="Anadir(Guid, ActividadCatalogo, Guid)"/> y quien comprueba una Actividad antes de que exista el contrato (el simulador «qué se le pedirá»,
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

    /// <summary>
    /// Añadir con un primer día propio, que no es pasado: una Actividad nueva no reescribe días ya vividos (B15b-5). Si el
    /// contrato ya empezó, que el alta sin primer día (<see cref="Anadir(Guid, ActividadCatalogo, Guid)"/>) no valga desde su
    /// inicio lo comprueba el Command, que conoce el contrato.
    /// </summary>
    public static ActividadContrato Anadir(
        Guid contratoAccesoId, ActividadCatalogo actividad, Guid anadidaPorUsuarioId, DateOnly vigenteDesde, DateOnly hoy)
    {
        if (vigenteDesde < hoy)
            throw new ArgumentException("Una Actividad se añade desde hoy como pronto: los días ya vividos no cambian.", nameof(vigenteDesde));
        var enContrato = Anadir(contratoAccesoId, actividad, anadidaPorUsuarioId);
        enContrato.VigenteDesde = vigenteDesde;
        return enContrato;
    }

    /// <summary>Cerrada sin último día: no vale ningún día.</summary>
    public bool EstaAnulada => CerradaEnUtc is not null && VigenteHasta is null;

    /// <summary>
    /// Si vale ese día: no está anulada y el día cae en <c>[VigenteDesde, VigenteHasta]</c>. Sin primer día vale desde el inicio
    /// del contrato, que acota quien mira el contrato, no la Actividad.
    /// </summary>
    public bool EstaVigenteEn(DateOnly fecha) =>
        !EstaAnulada && (VigenteDesde is null || VigenteDesde <= fecha) && (VigenteHasta is null || fecha <= VigenteHasta);

    /// <summary>
    /// Quitar la Actividad del contrato con su último día (D-2): hoy o una fecha futura, nunca pasada ni anterior a su primer
    /// día. Se cierra una sola vez, con motivo, quién y cuándo.
    /// </summary>
    /// <param name="ahoraUtc">La hora en que se cierra; la base exige que sea la hora en que se escribe.</param>
    /// <param name="hoy">El día de negocio (Europe/Madrid) de <paramref name="ahoraUtc"/>.</param>
    public void Cerrar(DateOnly ultimoDia, string motivo, Guid usuarioId, DateTime ahoraUtc, DateOnly hoy)
    {
        ExigirAbierta();
        if (ultimoDia < hoy)
            throw new ArgumentException("Una Actividad se quita con fecha de hoy o futura, nunca pasada (D-2).", nameof(ultimoDia));
        if (VigenteDesde is { } desde && ultimoDia < desde)
            throw new ArgumentException("Una Actividad no acaba antes de empezar: si aún no ha empezado, se anula.", nameof(ultimoDia));
        AplicarCierre(ultimoDia, motivo, usuarioId, ahoraUtc);
    }

    /// <summary>
    /// Anular la Actividad (cerrarla sin último día): solo si aún no ha empezado, es decir, si su primer día, o el inicio del
    /// contrato si no tiene uno propio, es posterior a hoy. Una ya empezada se cierra (<see cref="Cerrar"/>): anularla borraría
    /// días vividos.
    /// </summary>
    public void Anular(ContratoAcceso contrato, string motivo, Guid usuarioId, DateTime ahoraUtc, DateOnly hoy)
    {
        ArgumentNullException.ThrowIfNull(contrato);
        if (contrato.Id != ContratoAccesoId)
            throw new ArgumentException("El contrato no es el de la Actividad.", nameof(contrato));
        ExigirAbierta();
        if ((VigenteDesde ?? contrato.FechaInicio) <= hoy)
            throw new InvalidOperationException(
                "Solo se anula una Actividad que aún no ha empezado: una empezada se quita con fecha de hoy o futura (D-2).");
        AplicarCierre(null, motivo, usuarioId, ahoraUtc);
    }

    private void ExigirAbierta()
    {
        if (CerradaEnUtc is not null)
            throw new InvalidOperationException("La Actividad ya está cerrada: el cierre se escribe una sola vez.");
    }

    private void AplicarCierre(DateOnly? ultimoDia, string motivo, Guid usuarioId, DateTime ahoraUtc)
    {
        if (usuarioId == Guid.Empty)
            throw new ArgumentException("Falta quién quita la Actividad.", nameof(usuarioId));
        if (ahoraUtc.Kind != DateTimeKind.Utc)
            throw new ArgumentException("La hora del cierre va en UTC.", nameof(ahoraUtc));
        if (string.IsNullOrWhiteSpace(motivo))
            throw new ArgumentException("Falta el motivo por el que se quita la Actividad.", nameof(motivo));
        var motivoLimpio = motivo.Trim();
        if (motivoLimpio.Length > LongitudMaximaMotivoCierre)
            throw new ArgumentException($"Como máximo {LongitudMaximaMotivoCierre} caracteres en el motivo.", nameof(motivo));

        VigenteHasta = ultimoDia;
        CerradaEnUtc = ahoraUtc;
        CerradaPorUsuarioId = usuarioId;
        MotivoCierre = motivoLimpio;
    }
}
