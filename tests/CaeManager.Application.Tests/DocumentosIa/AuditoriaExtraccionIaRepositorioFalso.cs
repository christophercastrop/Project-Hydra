using CaeManager.Domain.DocumentosIa;

namespace CaeManager.Application.Tests.DocumentosIa;

public class AuditoriaExtraccionIaRepositorioFalso : IAuditoriaExtraccionIaRepository
{
    public List<AuditoriaExtraccionIa> Auditorias { get; } = [];

    /// <summary>Quien llama ya no tiene seleccionado el Tenant de las filas: su contexto no las encuentra.</summary>
    public bool FueraDelTenantActual { get; set; }

    public void Agregar(AuditoriaExtraccionIa auditoria) => Auditorias.Add(auditoria);

    public Task<AuditoriaExtraccionIa?> ObtenerPorIdAsync(Guid id, CancellationToken cancellationToken = default) =>
        Task.FromResult(FueraDelTenantActual ? null : Auditorias.FirstOrDefault(a => a.Id == id));
}
