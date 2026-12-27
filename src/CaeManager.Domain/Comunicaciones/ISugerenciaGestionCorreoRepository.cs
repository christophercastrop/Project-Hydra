namespace CaeManager.Domain.Comunicaciones;

public interface ISugerenciaGestionCorreoRepository
{
    Task<SugerenciaGestionCorreo?> ObtenerPorIdAsync(Guid id, CancellationToken cancellationToken = default);

    /// <summary>La sugerencia guardada de ese mensaje, con sus detalles, también si está resuelta.</summary>
    Task<SugerenciaGestionCorreo?> ObtenerDelMensajeAsync(Guid mensajeId, CancellationToken cancellationToken = default);

    void Agregar(SugerenciaGestionCorreo sugerencia);
}
