namespace CaeManager.Domain.Comunicaciones;

public interface ISugerenciaVisitaCorreoRepository
{
    Task<SugerenciaVisitaCorreo?> ObtenerPorIdAsync(Guid id, CancellationToken cancellationToken = default);

    /// <summary>Si ya hay una sugerencia guardada de ese mensaje, también si está resuelta.</summary>
    Task<bool> ExisteDelMensajeAsync(Guid mensajeId, CancellationToken cancellationToken = default);

    void Agregar(SugerenciaVisitaCorreo sugerencia);
}
