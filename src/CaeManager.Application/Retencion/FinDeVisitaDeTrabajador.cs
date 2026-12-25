namespace CaeManager.Application.Retencion;

/// <summary>
/// El día en que termina una Visita no cancelada en la que el Trabajador sigue incluido: una de las fechas desde las que
/// puede contar su plazo de conservación (<see cref="CriterioPurgaTrabajadores"/>). El Núcleo no conoce la Visita: solo
/// lee esta proyección, que resuelve quien la tiene (<see cref="IRetencionQueryContext.FinesDeVisita"/>).
/// </summary>
public sealed class FinDeVisitaDeTrabajador
{
    /// <summary>El Tenant propietario. Quien consulta acota por él de forma explícita.</summary>
    public required Guid TenantId { get; init; }
    public required Guid TrabajadorId { get; init; }
    public required DateOnly FechaFin { get; init; }
}
