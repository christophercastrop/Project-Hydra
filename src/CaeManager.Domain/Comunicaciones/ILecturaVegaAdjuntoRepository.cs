namespace CaeManager.Domain.Comunicaciones;

public interface ILecturaVegaAdjuntoRepository
{
    /// <summary>
    /// Guarda la lectura sola, en su propio SaveChanges. Devuelve <c>false</c>, sin lanzar y sin dejar nada rastreado, si
    /// el adjunto ya tenía una lectura guardada (otra réplica la escribió antes: violación del índice único por
    /// Tenant y adjunto). Cualquier otro error se propaga.
    /// </summary>
    Task<bool> GuardarSiNoExisteAsync(LecturaVegaAdjunto lectura, CancellationToken cancellationToken = default);
}
