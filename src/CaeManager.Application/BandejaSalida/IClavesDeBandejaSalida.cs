namespace CaeManager.Application.BandejaSalida;

/// <summary>
/// Lectura de la bandeja de salida del Tenant propietario del contexto para un productor que no nace de un comando (el servicio
/// diario de caducidades, IN-42): qué claves de idempotencia de un tipo de evento ya están registradas. Sirve para no intentar
/// registrar otra vez un hecho que el índice único (Tenant, Tipo, Clave) rechazaría: un choque de ese índice deshace todo el
/// guardado, así que el productor lo evita en vez de vivir de él (el índice sigue siendo la última barrera).
/// </summary>
public interface IClavesDeBandejaSalida
{
    /// <summary>De las <paramref name="claves"/> candidatas, las que ya existen para ese <paramref name="tipo"/> en el Tenant del contexto.</summary>
    Task<IReadOnlySet<string>> YaRegistradasAsync(string tipo, IReadOnlyCollection<string> claves, CancellationToken cancellationToken);
}
