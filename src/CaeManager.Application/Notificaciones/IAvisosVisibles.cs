using CaeManager.Domain.Notificaciones;

namespace CaeManager.Application.Notificaciones;

/// <summary>
/// De los avisos de la persona actual, los que puede leer ahora. Un aviso se guarda para una persona, pero lo que enlaza puede
/// salir después de su alcance: se comprueba al leer. El oculto no se borra ni se marca como leído.
/// </summary>
public interface IAvisosVisibles
{
    Task<IReadOnlyList<NotificacionUsuario>> FiltrarAsync(
        IReadOnlyList<NotificacionUsuario> avisos, CancellationToken cancellationToken);
}
