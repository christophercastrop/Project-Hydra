namespace CaeManager.Application.Common;

/// <summary>
/// Préstamo del contenido y de la reserva que cubre su guardado completo. El llamador conserva ambos
/// hasta que termina GuardarAsync. Cerrar el flujo no devuelve la reserva ni borra el contenido.
/// Una reserva cubre un solo guardado a la vez: no se presta a dos flujos concurrentes (la comprobación de
/// <see cref="TomarContenido"/> mira su tamaño, no si ya está prestada).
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

    public byte[] TomarContenido()
    {
        if (Position != 0 || _reserva.Bytes < Pico(Length))
            throw new InvalidOperationException("El guardado necesita el flujo completo y su reserva vigente.");

        Position = Length;
        return _contenido;
    }
}
