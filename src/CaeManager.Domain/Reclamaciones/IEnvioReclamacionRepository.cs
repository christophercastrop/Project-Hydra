namespace CaeManager.Domain.Reclamaciones;

public interface IEnvioReclamacionRepository
{
    /// <summary>
    /// El envío pendiente (sin reclamación registrada) más reciente de este usuario con esta huella, iniciado desde
    /// <paramref name="iniciadoDesdeUtc"/>; null si no hay ninguno. El filtro de Tenant lo pone el contexto.
    /// </summary>
    Task<EnvioReclamacion?> ObtenerPendienteAsync(
        Guid usuarioId, string huella, DateTime iniciadoDesdeUtc, CancellationToken cancellationToken);

    /// <summary>
    /// El envío con ese identificador, pendiente o ya registrado, rastreado por el contexto; null si no se ve. Para seguir
    /// apuntando en él después de que un guardado fallido haya soltado lo cargado.
    /// </summary>
    Task<EnvioReclamacion?> ObtenerPorIdAsync(Guid id, CancellationToken cancellationToken);

    void Agregar(EnvioReclamacion envio);
}
