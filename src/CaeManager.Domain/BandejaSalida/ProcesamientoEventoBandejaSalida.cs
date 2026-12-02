using CaeManager.Domain.Common;

namespace CaeManager.Domain.BandejaSalida;

/// <summary>
/// Marca durable de que un suscriptor ya procesó un <see cref="EventoBandejaSalida"/>. El suscriptor la escribe en la misma
/// transacción que su efecto, y el índice único (evento, suscriptor) impide que un reproceso —la entrega es al menos una
/// vez— duplique el efecto (plan Inbound § 3.3, «idempotencia y orden»). Guarda la <see cref="SecuenciaEvento"/> procesada
/// para que una reacción pueda descartar un hecho más antiguo que el último que ya aplicó.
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

    public long SecuenciaEvento { get; private set; }

    public DateTime ProcesadoEnUtc { get; private set; }

    private ProcesamientoEventoBandejaSalida()
    {
        // Requerido por EF Core.
    }
}
