namespace CaeManager.Application.Common;

/// <summary>
/// Serializa el alta de técnico y la baja del Trabajador dentro de la transacción que las guarda.
/// Hay que leer el estado y comprobar la cartera después de obtener el candado.
/// </summary>
public interface ICandadoTrabajador
{
    Task<bool> TomarAsync(IReadOnlyCollection<Guid> trabajadores, CancellationToken cancellationToken);
}
