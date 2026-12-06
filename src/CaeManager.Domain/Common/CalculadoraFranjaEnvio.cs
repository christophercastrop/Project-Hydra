namespace CaeManager.Domain.Common;

public readonly record struct ResultadoFranjaEnvio(DateTimeOffset EnviarDesdeUtc, string IdiomaCorreo);

/// <summary>Calcula el primer instante elegible de envío de un correo a un destinatario.</summary>
public static class CalculadoraFranjaEnvio
{
    /// <summary>
    /// Usa la franja local diaria [apertura, cierre). Fuera de ella o en día no laborable,
    /// busca la primera hora de la franja que exista a partir del siguiente día laborable local.
    /// </summary>
    public static ResultadoFranjaEnvio Calcular(
        DateTimeOffset instanteRedaccion,
        TimeOnly apertura,
        TimeOnly cierre,
        CalendarioLaboralDestinatario calendario,
        TimeZoneInfo zonaHorariaDestinatario,
        string idiomaCorreo,
        bool enviarAhora)
    {
        ArgumentNullException.ThrowIfNull(calendario);
        ArgumentNullException.ThrowIfNull(zonaHorariaDestinatario);
        ArgumentException.ThrowIfNullOrWhiteSpace(idiomaCorreo);
        if (cierre <= apertura)
            throw new ArgumentException("El cierre debe ser posterior a la apertura dentro del mismo día.", nameof(cierre));

        if (enviarAhora)
            return new(instanteRedaccion.ToUniversalTime(), idiomaCorreo);

        var redaccionLocal = TimeZoneInfo.ConvertTime(instanteRedaccion, zonaHorariaDestinatario);
        var fechaLocal = DateOnly.FromDateTime(redaccionLocal.DateTime);
        var horaLocal = TimeOnly.FromDateTime(redaccionLocal.DateTime);
        if (horaLocal >= apertura && horaLocal < cierre && calendario.EsLaborable(fechaLocal))
            return new(instanteRedaccion.ToUniversalTime(), idiomaCorreo);

        while (fechaLocal < DateOnly.MaxValue)
        {
            fechaLocal = fechaLocal.AddDays(1);
            if (!calendario.EsLaborable(fechaLocal))
                continue;

            var aperturaLocal = fechaLocal.ToDateTime(apertura, DateTimeKind.Unspecified);
            var cierreLocal = fechaLocal.ToDateTime(cierre, DateTimeKind.Unspecified);
            var primeraHora = PrimeraHoraExistente(aperturaLocal, cierreLocal, zonaHorariaDestinatario);
            if (primeraHora is { } hora)
                return new(EnUtc(hora, zonaHorariaDestinatario), idiomaCorreo);
        }

        throw new InvalidOperationException("No queda ninguna fecha representable con una franja de envío válida.");
    }

    private static DateTime? PrimeraHoraExistente(DateTime apertura, DateTime cierre, TimeZoneInfo zona)
    {
        if (!zona.IsInvalidTime(apertura))
            return apertura;

        // Si el salto de hora ocupa toda la franja, ese día carece de apertura.
        var primeraValida = cierre.AddTicks(-1);
        if (zona.IsInvalidTime(primeraValida))
            return null;

        // Busca el final del salto con precisión de un tick, incluso con una apertura fraccionaria.
        var ultimaInvalida = apertura;
        while (primeraValida.Ticks - ultimaInvalida.Ticks > 1)
        {
            var mitad = ultimaInvalida.AddTicks((primeraValida.Ticks - ultimaInvalida.Ticks) / 2);
            if (zona.IsInvalidTime(mitad))
                ultimaInvalida = mitad;
            else
                primeraValida = mitad;
        }

        return primeraValida;
    }

    private static DateTimeOffset EnUtc(DateTime horaLocal, TimeZoneInfo zona)
    {
        if (zona.IsAmbiguousTime(horaLocal))
        {
            // El mayor desfase da la primera ocurrencia de la hora repetida en UTC.
            var desfase = zona.GetAmbiguousTimeOffsets(horaLocal).Max();
            return new DateTimeOffset(horaLocal, desfase).ToUniversalTime();
        }

        return new DateTimeOffset(TimeZoneInfo.ConvertTimeToUtc(horaLocal, zona));
    }
}
