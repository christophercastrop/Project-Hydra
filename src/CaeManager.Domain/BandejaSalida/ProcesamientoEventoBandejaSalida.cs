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
/// La escribe el despachador, no el suscriptor, en la misma transacción y el mismo guardado que el efecto del suscriptor:
/// si el guardado choca con el índice único es que otro despachador ya lo procesó, y la transacción entera (efecto incluido)
/// se deshace.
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

    /// <summary>Marca que <paramref name="suscriptor"/> procesó el evento; espeja el CHECK de la tabla.</summary>
    public static ProcesamientoEventoBandejaSalida Registrar(Guid eventoId, string suscriptor, DateTime procesadoEnUtc)
    {
        if (eventoId == Guid.Empty)
            throw new ArgumentException("La marca nombra el evento procesado.", nameof(eventoId));
        if (string.IsNullOrWhiteSpace(suscriptor))
            throw new ArgumentException("El suscriptor tiene un nombre estable.", nameof(suscriptor));
        if (suscriptor.Length > LongitudMaximaSuscriptor)
            throw new ArgumentException($"Como mucho {LongitudMaximaSuscriptor} caracteres.", nameof(suscriptor));

        return new ProcesamientoEventoBandejaSalida
        {
            EventoId = eventoId,
            Suscriptor = suscriptor,
            ProcesadoEnUtc = procesadoEnUtc,
        };
    }
}
