using CaeManager.Domain.Incidencias;

namespace CaeManager.Application.Tests.Incidencias;

/// <summary>Fake en memoria — los handlers de Application se prueban sin base de datos (ver Project-Hydra-Negocio/tecnico/CODING_STANDARDS.md).</summary>
public class IncidenciaRepositorioFalso : IIncidenciaRepository
{
    public List<Incidencia> Incidencias { get; } = [];

    public Action? AlBloquearAlta { get; set; }

    public Task<bool> BloquearAltaAsync(CancellationToken cancellationToken)
    {
        AlBloquearAlta?.Invoke();
        return Task.FromResult(true);
    }

    public Task<Incidencia?> ObtenerPorIdAsync(Guid id, CancellationToken cancellationToken = default) =>
        Task.FromResult(Incidencias.FirstOrDefault(i => i.Id == id));

    public void Agregar(Incidencia incidencia) => Incidencias.Add(incidencia);
}
