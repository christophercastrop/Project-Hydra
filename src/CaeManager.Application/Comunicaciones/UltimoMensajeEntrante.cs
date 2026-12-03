using CaeManager.Domain.Comunicaciones;

namespace CaeManager.Application.Comunicaciones;

/// <summary>
/// Elige «el último entrante» de un hilo con desempate determinista: FechaUtc descendente y, a igual FechaUtc,
/// Id descendente con el orden de <c>uuid</c> de PostgreSQL (memcmp sobre los 16 bytes en orden de red). Es el mismo
/// criterio que <c>ORDER BY "FechaUtc" DESC, "Id" DESC LIMIT 1</c> en la base de datos, así que el «Para» que
/// anuncia la vista de propuestas y el destinatario real del envío coinciden. La comparación se
/// hace sobre los bytes en orden de red a propósito, sin depender del orden interno de <see cref="Guid"/>:
/// <c>ToByteArray()</c> sin <c>bigEndian</c> (orden de memoria de .NET) sí ordenaría distinto.
/// </summary>
public static class UltimoMensajeEntrante
{
    public static Mensaje? Elegir(IEnumerable<Mensaje> mensajesEntrantes)
    {
        Mensaje? elegido = null;
        foreach (var mensaje in mensajesEntrantes)
            if (elegido is null || EsPosterior(mensaje, elegido))
                elegido = mensaje;
        return elegido;
    }

    /// <summary>Orden de PostgreSQL para <c>uuid</c>: byte a byte sobre la forma de red (big-endian) del Guid.</summary>
    public static int CompararComoPostgres(Guid a, Guid b) =>
        a.ToByteArray(bigEndian: true).AsSpan().SequenceCompareTo(b.ToByteArray(bigEndian: true));

    private static bool EsPosterior(Mensaje candidato, Mensaje actual)
    {
        var porFecha = candidato.FechaUtc.CompareTo(actual.FechaUtc);
        return porFecha != 0 ? porFecha > 0 : CompararComoPostgres(candidato.Id, actual.Id) > 0;
    }
}
