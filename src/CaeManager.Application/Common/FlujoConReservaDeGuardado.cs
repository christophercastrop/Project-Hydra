namespace CaeManager.Application.Common;

/// <summary>
/// Préstamo del contenido y de la reserva que cubre su guardado completo. El llamador conserva ambos
/// hasta que termina GuardarAsync. Cerrar el flujo no devuelve la reserva ni borra el contenido.
/// Una reserva cubre un solo guardado a la vez: no se presta a dos flujos concurrentes (la comprobación de
/// <see cref="TomarContenido"/> mira su tamaño, no si ya está prestada).
/// <para>
/// Mientras el PDF espera en el formulario, su reserva cubre solo el contenido; <see cref="Prestar"/> la hace crecer
/// hasta el pico del guardado justo al publicar, y quien la conserva para reintentar la vuelve a reducir
/// (decisión de la coordinadora, 2026-12-12: no se retiene el triple mientras el formulario espera).
/// </para>
/// </summary>
public sealed class FlujoConReservaDeGuardado : MemoryStream
{
    private readonly byte[] _contenido;
    private readonly ReservaMemoriaDocumentos _reserva;

    public FlujoConReservaDeGuardado(byte[] contenido, ReservaMemoriaDocumentos reserva)
        : base(contenido, writable: false)
    {
        ArgumentNullException.ThrowIfNull(reserva);
        _contenido = contenido;
        _reserva = reserva;
    }

    // Claro, cifrado y copia intermedia de Data Protection, más cabecera, IV, relleno y MAC.
    public const int FactorClaroYCifrado = 3;
    public const int MargenCifradoBytes = 4 * 1024;
    public static long Pico(long longitud) => checked(FactorClaroYCifrado * longitud + MargenCifradoBytes);

    /// <summary>
    /// Hace crecer la reserva de quien llama (la misma, no otra) hasta el pico del guardado de <paramref name="contenido"/> y
    /// la presta con él. No espera hueco: quien llama ya retiene su reserva, y esperar con ella retenida haría que varias
    /// operaciones se esperasen entre sí.
    /// </summary>
    /// <exception cref="PresupuestoMemoriaAgotadoException">
    /// No hay hueco ahora para el cifrado: la reserva queda como estaba y quien llama conserva el contenido.
    /// </exception>
    public static FlujoConReservaDeGuardado Prestar(byte[] contenido, ReservaMemoriaDocumentos reserva)
    {
        ArgumentNullException.ThrowIfNull(contenido);
        ArgumentNullException.ThrowIfNull(reserva);
        if (!reserva.TryAmpliarA(Pico(contenido.LongLength)))
            throw new PresupuestoMemoriaAgotadoException();

        return new FlujoConReservaDeGuardado(contenido, reserva);
    }

    public byte[] TomarContenido()
    {
        if (Position != 0 || _reserva.Bytes < Pico(Length))
            throw new InvalidOperationException("El guardado necesita el flujo completo y su reserva vigente.");

        Position = Length;
        return _contenido;
    }
}
