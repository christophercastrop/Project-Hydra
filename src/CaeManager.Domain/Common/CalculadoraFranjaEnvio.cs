namespace CaeManager.Domain.Common;

public readonly record struct ResultadoFranjaEnvio(DateTimeOffset EnviarDesdeUtc, string IdiomaCorreo);

/// <summary>Calcula el primer instante elegible de envío de un correo a un destinatario.</summary>
/// <remarks>
/// Si el cambio de hora hace que la apertura sea inexistente, se usa el primer tick válido
/// dentro de la franja. Si la apertura se repite, se usa la primera ocurrencia elegible.
/// Si el salto abarca toda la franja, se salta ese día.
/// El instante de envío nunca es anterior al de redacción. En el envío programado,
/// su hora local siempre pertenece a la franja.
/// </remarks>
public static class CalculadoraFranjaEnvio
{
    /// <summary>
    /// Usa la franja local diaria [apertura, cierre). Si la redacción es anterior a la apertura,
    /// busca una apertura válida desde ese mismo día. Desde el cierre, busca a partir del día
    /// siguiente. Solo considera días laborables para el destinatario.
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

        var primerDia = fechaLocal.DayNumber + (horaLocal < apertura ? 0 : 1);
        for (var numeroDia = primerDia; numeroDia <= DateOnly.MaxValue.DayNumber; numeroDia++)
        {
            var fechaCandidata = DateOnly.FromDayNumber(numeroDia);
            if (!calendario.EsLaborable(fechaCandidata))
                continue;

            var aperturaLocal = fechaCandidata.ToDateTime(apertura, DateTimeKind.Unspecified);
            var cierreLocal = fechaCandidata.ToDateTime(cierre, DateTimeKind.Unspecified);
            var primeraHora = PrimeraHoraExistente(aperturaLocal, cierreLocal, zonaHorariaDestinatario);
            if (primeraHora is not { } hora)
                continue;

            if (zonaHorariaDestinatario.IsAmbiguousTime(hora))
            {
                var cierreAmbiguo = zonaHorariaDestinatario.IsAmbiguousTime(cierreLocal);
                DateTimeOffset? cierreUtc = cierreAmbiguo || zonaHorariaDestinatario.IsInvalidTime(cierreLocal)
                    ? null
                    : new DateTimeOffset(TimeZoneInfo.ConvertTimeToUtc(cierreLocal, zonaHorariaDestinatario));

                // El mayor desfase da la primera ocurrencia. Un cierre repetido usa el mismo desfase.
                foreach (var desfase in zonaHorariaDestinatario.GetAmbiguousTimeOffsets(hora).OrderDescending())
                {
                    var candidato = new DateTimeOffset(hora, desfase);
                    var cierreOcurrencia = cierreAmbiguo ? new DateTimeOffset(cierreLocal, desfase) : cierreUtc;
                    if (candidato >= instanteRedaccion && (cierreOcurrencia is not { } limite || candidato < limite))
                        return new(candidato.ToUniversalTime(), idiomaCorreo);
                }

                continue;
            }

            var candidatoUtc = new DateTimeOffset(TimeZoneInfo.ConvertTimeToUtc(hora, zonaHorariaDestinatario));
            if (candidatoUtc >= instanteRedaccion)
                return new(candidatoUtc, idiomaCorreo);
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
}
