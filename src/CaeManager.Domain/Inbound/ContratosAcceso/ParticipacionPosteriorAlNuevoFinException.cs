namespace CaeManager.Domain.Inbound.ContratosAcceso;

/// <summary>
/// Acortar el fin de un contrato de acceso dejaría fuera una Participación activa cuya alta es posterior al nuevo fin
/// (B-1). Es una <see cref="ArgumentException"/> sobre <c>fechaFin</c>, pero con tipo propio para que la aplicación la
/// traduzca a su código de error sin reenviar este mensaje, que no es un texto de interfaz aprobado.
/// </summary>
public sealed class ParticipacionPosteriorAlNuevoFinException(Guid participacionId, DateOnly fechaAlta)
    : ArgumentException(
        $"Antes de acortar el contrato de acceso, anula o retira la Participación {participacionId} con alta el {fechaAlta:yyyy-MM-dd}.",
        "fechaFin")
{
    public Guid ParticipacionId { get; } = participacionId;
    public DateOnly FechaAlta { get; } = fechaAlta;
}
