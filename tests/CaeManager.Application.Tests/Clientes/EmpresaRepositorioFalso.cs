using CaeManager.Domain.Empresas;

namespace CaeManager.Application.Tests.Clientes;

/// <summary>
/// Fake en memoria — los handlers de Application se prueban sin base de
/// datos (ver Project-Hydra-Negocio/tecnico/CODING_STANDARDS.md). F3b: reemplaza a
/// <c>ClienteRepositorioFalso</c> — desde la congelación, "Cliente" es
/// Empresa contraparte (<see cref="Empresa.CrearComoCliente"/>).
/// </summary>
public class EmpresaRepositorioFalso : IEmpresaRepository
{
    public List<Empresa> Empresas { get; } = [];
    public bool TieneCentrosActivos { get; set; }

    /// <summary>Control fino por id, para probar éxito parcial en borrado en lote (P3-31) sin afectar <see cref="TieneCentrosActivos"/>.</summary>
    public HashSet<Guid> IdsConCentrosActivos { get; } = [];

    /// <summary>F3b-Subcontrata: análogo a <see cref="IdsConCentrosActivos"/> pero para <see cref="TieneTrabajadoresComoSubcontrataAsync"/>.</summary>
    public HashSet<Guid> IdsConTrabajadoresComoSubcontrata { get; } = [];

    /// <summary>Las Empresas con algún Vehículo activo (<see cref="TieneVehiculosAsync"/>).</summary>
    public HashSet<Guid> IdsConVehiculos { get; } = [];

    /// <summary>Como el filtro global de la base, no devuelve una Empresa de la Papelera.</summary>
    public Task<Empresa?> ObtenerPorIdAsync(Guid id, CancellationToken cancellationToken = default) =>
        Task.FromResult(Empresas.FirstOrDefault(e => e.Id == id && !e.EstaEliminado));

    /// <summary>
    /// De dónde lee <see cref="ListarActualizadasAsync"/>: por defecto, <see cref="Empresas"/>; un arnés que siembra las
    /// Empresas en un contexto de consulta falso lo apunta allí.
    /// </summary>
    public Func<IEnumerable<Empresa>>? Existentes { get; set; }

    /// <summary>
    /// Lo que otra operación confirma en la base mientras se espera el candado. Solo lo ve la lectura «…Actualizadas»,
    /// igual que EF, que no repone una instancia ya rastreada salvo que se relea.
    /// </summary>
    public Action<Empresa>? CambioEnLaBase { get; set; }

    public Task<IReadOnlyList<Empresa>> ListarActualizadasAsync(CancellationToken cancellationToken = default)
    {
        var existentes = (Existentes?.Invoke() ?? Empresas).ToList();
        foreach (var empresa in existentes)
            CambioEnLaBase?.Invoke(empresa);
        return Task.FromResult<IReadOnlyList<Empresa>>(existentes.Where(e => !e.EstaEliminado).ToList());
    }

    public Task<bool> ExisteConRazonSocialAsync(string razonSocial, Guid? excluirId = null, CancellationToken cancellationToken = default) =>
        Task.FromResult(ActivasPorRazonSocial(razonSocial).Any(e => e.Id != excluirId));

    public Task<IReadOnlyList<Empresa>> ListarActivasPorRazonSocialAsync(string razonSocial, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<Empresa>>(ActivasPorRazonSocial(razonSocial).ToList());

    private IEnumerable<Empresa> ActivasPorRazonSocial(string razonSocial) =>
        Empresas.Where(e => !e.EstaEliminado && e.TenantId == TenantPropietarioId
            && string.Equals(e.RazonSocial, razonSocial.Trim(), StringComparison.OrdinalIgnoreCase));

    public Guid TenantPropietarioId { get; set; }

    /// <summary>Cuántas consultas de duplicado por un solo CIF o una sola razón social se han hecho (#1991).</summary>
    public int ConsultasDeDuplicadoUnitarias { get; private set; }

    /// <summary>Cuántas veces se ha leído el catálogo de identidades entero (#1991).</summary>
    public int LecturasDeIdentidades { get; private set; }

    public Task<Empresa?> ObtenerDuplicadaPorRazonSocialAsync(string razonSocial, Guid? excluirId = null, CancellationToken cancellationToken = default)
    {
        ConsultasDeDuplicadoUnitarias++;
        return Task.FromResult(Empresas.FirstOrDefault(e => e.TenantId == TenantPropietarioId
            && e.RazonSocial == razonSocial.Trim() && e.Id != excluirId));
    }

    public Task<IReadOnlyList<Empresa>> ListarPorRazonSocialIncluyendoBajasAsync(string razonSocial, CancellationToken cancellationToken = default)
    {
        ConsultasDeDuplicadoUnitarias++;
        return Task.FromResult<IReadOnlyList<Empresa>>(Empresas.Where(e => e.TenantId == TenantPropietarioId
            && string.Equals(e.RazonSocial, razonSocial.Trim(), StringComparison.OrdinalIgnoreCase)).ToList());
    }

    public Task<Empresa?> ObtenerDuplicadaPorCifAsync(string cif, Guid? excluirId = null, CancellationToken cancellationToken = default)
    {
        ConsultasDeDuplicadoUnitarias++;
        return Task.FromResult(Empresas.FirstOrDefault(e => e.TenantId == TenantPropietarioId
            && e.Cif == cif.Trim().ToUpperInvariant() && e.Id != excluirId));
    }

    public Task<IReadOnlyList<IdentidadEmpresa>> ListarIdentidadesIncluyendoBajasAsync(CancellationToken cancellationToken = default)
    {
        LecturasDeIdentidades++;
        return Task.FromResult<IReadOnlyList<IdentidadEmpresa>>(Empresas.Where(e => e.TenantId == TenantPropietarioId)
            .Select(e => new IdentidadEmpresa(e.Id, e.Cif, e.RazonSocial, e.EstaEliminado)).ToList());
    }

    public Task<bool> ExisteConCifAsync(string cif, Guid? excluirId = null, CancellationToken cancellationToken = default) =>
        Task.FromResult(Empresas.Any(e => e.Cif == cif && e.Id != excluirId));

    public Task<bool> TieneTrabajadoresAsync(Guid empresaId, CancellationToken cancellationToken = default) =>
        Task.FromResult(false);

    public Task<bool> TieneCentrosComoTitularAsync(Guid empresaId, CancellationToken cancellationToken = default) =>
        Task.FromResult(TieneCentrosActivos || IdsConCentrosActivos.Contains(empresaId));

    public Task<bool> TieneTrabajadoresComoSubcontrataAsync(Guid empresaId, CancellationToken cancellationToken = default) =>
        Task.FromResult(IdsConTrabajadoresComoSubcontrata.Contains(empresaId));

    public Task<bool> TieneVehiculosAsync(Guid empresaId, CancellationToken cancellationToken = default) =>
        Task.FromResult(IdsConVehiculos.Contains(empresaId));

    /// <summary>
    /// No pone el Tenant propietario en la Empresa (en la base lo hace el guardado): con <see cref="TenantPropietarioId"/> fijado,
    /// las consultas de este doble que filtran por Tenant (<c>ObtenerDuplicadaPor…</c>, <see cref="ExisteConRazonSocialAsync"/> y
    /// <see cref="ListarIdentidadesIncluyendoBajasAsync"/>) no ven lo que el propio handler acaba de agregar.
    /// </summary>
    public void Agregar(Empresa empresa) => Empresas.Add(empresa);
}
