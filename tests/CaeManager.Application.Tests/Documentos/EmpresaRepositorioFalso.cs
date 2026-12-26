using CaeManager.Domain.Empresas;

namespace CaeManager.Application.Tests.Documentos;

public class EmpresaRepositorioFalso : IEmpresaRepository
{
    public List<Empresa> Empresas { get; } = [];

    public Task<Empresa?> ObtenerPorIdAsync(Guid id, CancellationToken cancellationToken = default) =>
        Task.FromResult(Empresas.FirstOrDefault(e => e.Id == id));

    public Task<IReadOnlyList<Empresa>> ListarActualizadasAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<Empresa>>(Empresas.Where(e => !e.EstaEliminado).ToList());

    public Task<bool> ExisteConRazonSocialAsync(string razonSocial, Guid? excluirId = null, CancellationToken cancellationToken = default) =>
        Task.FromResult(Empresas.Any(e => e.RazonSocial == razonSocial && e.Id != excluirId));

    public Guid TenantPropietarioId { get; set; }

    public Task<IReadOnlyList<Empresa>> ListarActivasPorRazonSocialAsync(string razonSocial, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<Empresa>>(Empresas.Where(e => !e.EstaEliminado && e.TenantId == TenantPropietarioId
            && string.Equals(e.RazonSocial, razonSocial.Trim(), StringComparison.OrdinalIgnoreCase)).ToList());

    public Task<Empresa?> ObtenerDuplicadaPorRazonSocialAsync(string razonSocial, Guid? excluirId = null, CancellationToken cancellationToken = default) =>
        Task.FromResult(Empresas.FirstOrDefault(e => e.TenantId == TenantPropietarioId
            && e.RazonSocial == razonSocial.Trim() && e.Id != excluirId));

    public Task<IReadOnlyList<Empresa>> ListarPorRazonSocialIncluyendoBajasAsync(string razonSocial, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<Empresa>>(Empresas.Where(e => e.TenantId == TenantPropietarioId
            && string.Equals(e.RazonSocial, razonSocial.Trim(), StringComparison.OrdinalIgnoreCase)).ToList());

    public Task<IReadOnlyList<IdentidadEmpresa>> ListarIdentidadesIncluyendoBajasAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<IdentidadEmpresa>>(Empresas.Where(e => e.TenantId == TenantPropietarioId)
            .Select(e => new IdentidadEmpresa(e.Id, e.Cif, e.RazonSocial, e.EstaEliminado)).ToList());

    public Task<Empresa?> ObtenerDuplicadaPorCifAsync(string cif, Guid? excluirId = null, CancellationToken cancellationToken = default) =>
        Task.FromResult(Empresas.FirstOrDefault(e => e.TenantId == TenantPropietarioId
            && e.Cif == cif.Trim().ToUpperInvariant() && e.Id != excluirId));

    public Task<bool> ExisteConCifAsync(string cif, Guid? excluirId = null, CancellationToken cancellationToken = default) =>
        Task.FromResult(Empresas.Any(e => e.Cif == cif && e.Id != excluirId));

    public Task<bool> TieneTrabajadoresAsync(Guid empresaId, CancellationToken cancellationToken = default) =>
        Task.FromResult(false);

    public Task<bool> TieneCentrosComoTitularAsync(Guid empresaId, CancellationToken cancellationToken = default) =>
        Task.FromResult(false);

    public Task<bool> TieneTrabajadoresComoSubcontrataAsync(Guid empresaId, CancellationToken cancellationToken = default) =>
        Task.FromResult(false);

    public Task<bool> TieneVehiculosAsync(Guid empresaId, CancellationToken cancellationToken = default) =>
        Task.FromResult(false);

    public void Agregar(Empresa empresa) => Empresas.Add(empresa);
}
