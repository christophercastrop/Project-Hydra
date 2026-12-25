namespace CaeManager.Application.Trabajadores;

/// <summary>
/// Qué Trabajadores son voluntarios inactivos. La actividad de un voluntario la dan sus Proyectos, que el Núcleo no conoce:
/// la responde quien los tiene.
/// </summary>
public interface IVoluntariosInactivos
{
    /// <summary>De esos Trabajadores, los que son voluntarios inactivos a día de hoy.</summary>
    Task<IReadOnlySet<Guid>> EntreAsync(IReadOnlyCollection<Guid> trabajadorIds, CancellationToken cancellationToken);
}
