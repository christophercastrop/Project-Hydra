using CaeManager.Domain.Common;

namespace CaeManager.Domain.BandejaSalida;

/// <summary>
/// Un evento de dominio en la bandeja de salida transaccional (outbox) de su Tenant propietario: el hecho se escribe en la
/// misma transacción que el cambio de dominio que lo produce, y un despachador de fondo lo entrega después a sus
/// suscriptores (IN-41, plan Inbound § 3.1; diseño REC-022, § 5.1).
///
/// <para>
/// <b>Entrega al menos una vez.</b> Un evento reclamado cuyo proceso muere vuelve a estar disponible al vencer su reclamo.
/// La idempotencia del efecto la da <see cref="ProcesamientoEventoBandejaSalida"/>, que cada suscriptor escribe en la misma
/// transacción que su efecto.
/// </para>
///
/// <para>
/// <b>El payload lleva referencias, nunca datos personales</b> (identificadores de agregado, fechas, códigos de catálogo):
/// así la fila no es un almacén paralelo de datos que haya que purgar. <see cref="ClaveIdempotencia"/> es obligatoria y no
/// vacía: con una clave nulable el índice único no impediría nada, porque PostgreSQL trata los NULL como distintos.
/// </para>
///
/// <para>
/// <b>Sin orden garantizado.</b> No hay secuencia: una global revelaría el volumen de eventos de los demás Tenants y, al
/// asignarse al insertar y no al confirmar, tampoco daría el orden de confirmación. El despacho sigue
/// (<see cref="SiguienteIntentoEnUtc"/>, <see cref="OcurridoEnUtc"/>, Id) sin prometer orden; una reacción que necesite
/// orden lo toma del estado de su agregado, no del orden de llegada.
/// </para>
///
/// <para>
/// Sin constructor público ni métodos todavía: este incremento solo define la tabla y su RLS. La escritura y el despacho
/// llegan en el incremento siguiente.
/// </para>
/// </summary>
public class EventoBandejaSalida : EntidadConTenant
{
    public const int LongitudMaximaTipo = 120;
    public const int LongitudMaximaClaveIdempotencia = 200;
    public const int LongitudMaximaUltimoError = 500;

    /// <summary>Nombre estable del hecho, con su módulo (p. ej. <c>Inbound.DocumentoValidado</c>).</summary>
    public string Tipo { get; private set; } = null!;

    /// <summary>Versión del esquema del <see cref="Payload"/> para este <see cref="Tipo"/>; empieza en 1.</summary>
    public short VersionEsquema { get; private set; }

    /// <summary>El agregado que produjo el hecho.</summary>
    public Guid AgregadoId { get; private set; }

    /// <summary>JSON con referencias, sin datos personales.</summary>
    public string Payload { get; private set; } = null!;

    /// <summary>Determinista por tipo: dos registros del mismo hecho chocan en el índice único.</summary>
    public string ClaveIdempotencia { get; private set; } = null!;

    public DateTime OcurridoEnUtc { get; private set; }

    public EstadoEventoBandejaSalida Estado { get; private set; }

    public int Intentos { get; private set; }

    /// <summary>A partir de cuándo puede reclamarse (el alta, o el final de la espera tras un fallo).</summary>
    public DateTime SiguienteIntentoEnUtc { get; private set; }

    /// <summary>Hasta cuándo lo tiene reclamado un despachador; vencido, otro puede reclamarlo.</summary>
    public DateTime? ReclamadoHastaUtc { get; private set; }

    public DateTime? DespachadoEnUtc { get; private set; }

    /// <summary>Clasificación y mensaje saneado del último fallo; nunca la excepción cruda.</summary>
    public string? UltimoError { get; private set; }

    private EventoBandejaSalida()
    {
        // Requerido por EF Core.
    }
}

/// <summary>Estados de un <see cref="EventoBandejaSalida"/>; se guardan como smallint con valores congelados.</summary>
public enum EstadoEventoBandejaSalida : short
{
    Pendiente = 0,
    Despachado = 1,
    Fallido = 2,
}
