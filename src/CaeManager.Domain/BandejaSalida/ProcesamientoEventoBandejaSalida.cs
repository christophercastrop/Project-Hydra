using CaeManager.Domain.Common;

namespace CaeManager.Domain.BandejaSalida;

/// <summary>
/// Marca durable de que un suscriptor ya procesó un <see cref="EventoBandejaSalida"/>. El suscriptor la escribe en la misma
/// transacción que su efecto, y el índice único (evento, suscriptor) impide que un reproceso —la entrega es al menos una
/// vez— duplique el efecto (plan Inbound § 3.3, «idempotencia y orden»): la marca identifica exactamente el evento
/// procesado. La FK es compuesta con el Tenant propietario, así que una marca nunca puede apuntar a un evento de otro
/// Tenant (las FK se comprueban sin RLS).
///
/// <para>
/// Sin constructor público ni métodos todavía: este incremento solo define la tabla y su RLS.
/// </para>
/// </summary>
public class ProcesamientoEventoBandejaSalida : EntidadConTenant
{
    public const int LongitudMaximaSuscriptor = 120;

    public Guid EventoId { get; private set; }

    /// <summary>Nombre estable del suscriptor.</summary>
    public string Suscriptor { get; private set; } = null!;

    public DateTime ProcesadoEnUtc { get; private set; }

    private ProcesamientoEventoBandejaSalida()
    {
        // Requerido por EF Core.
    }
}
