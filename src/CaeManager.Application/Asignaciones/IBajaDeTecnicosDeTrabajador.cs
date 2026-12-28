namespace CaeManager.Application.Asignaciones;

/// <summary>
/// Puerto del Núcleo para dar de baja a un Trabajador como técnico de los Proyectos, que son de Outbound. No guarda: lo hace el
/// comando que lo elimina, con el mismo guardado que sus asignaciones.
/// </summary>
public interface IBajaDeTecnicosDeTrabajador
{
    /// <summary>Le da de baja ese día en cada Proyecto en el que siguiera, también donde ya tuviera una baja posterior.</summary>
    Task DarDeBajaAsync(Guid trabajadorId, DateOnly fecha, CancellationToken cancellationToken = default);
}
