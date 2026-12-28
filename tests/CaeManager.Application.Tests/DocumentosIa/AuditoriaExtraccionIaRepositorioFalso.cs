using CaeManager.Domain.DocumentosIa;

namespace CaeManager.Application.Tests.DocumentosIa;

public class AuditoriaExtraccionIaRepositorioFalso : IAuditoriaExtraccionIaRepository
{
    public List<AuditoriaExtraccionIa> Auditorias { get; } = [];

    public void Agregar(AuditoriaExtraccionIa auditoria) => Auditorias.Add(auditoria);

    public Task<AuditoriaExtraccionIa?> ObtenerPorIdAsync(Guid id, CancellationToken cancellationToken = default) =>
        Task.FromResult(Auditorias.FirstOrDefault(a => a.Id == id));
}
