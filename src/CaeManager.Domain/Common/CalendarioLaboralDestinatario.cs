namespace CaeManager.Domain.Common;

/// <summary>Días laborables y festivos expresados en fechas locales del destinatario del correo.</summary>
public sealed class CalendarioLaboralDestinatario
{
    private readonly HashSet<DayOfWeek> _diasLaborables;
    private readonly HashSet<DateOnly> _festivos;

    public CalendarioLaboralDestinatario(IEnumerable<DayOfWeek> diasLaborables, IEnumerable<DateOnly> festivos)
    {
        ArgumentNullException.ThrowIfNull(diasLaborables);
        ArgumentNullException.ThrowIfNull(festivos);

        _diasLaborables = diasLaborables.ToHashSet();
        if (_diasLaborables.Count == 0 || _diasLaborables.Any(dia => !Enum.IsDefined(dia)))
            throw new ArgumentException("Indica uno o más días laborables con valores válidos de la semana.", nameof(diasLaborables));

        _festivos = festivos.ToHashSet();
    }

    public bool EsLaborable(DateOnly fechaLocal) =>
        _diasLaborables.Contains(fechaLocal.DayOfWeek) && !_festivos.Contains(fechaLocal);
}
