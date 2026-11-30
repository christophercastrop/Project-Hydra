using CaeManager.Infrastructure.Autenticacion;

namespace CaeManager.Web.Tests;

/// <summary>
/// La generación de la política de la extensión por Tenant propietario, en memoria (#2294). Un Tenant sin entrada está
/// en la generación 0, como el que no tiene fila de ajustes; uno marcado como ilegible devuelve <c>null</c>.
/// Registra qué Tenant se consultó para comprobar que es el propietario de la cuenta y no otro.
/// </summary>
internal sealed class GeneracionPoliticaExtensionFalsa : IGeneracionPoliticaExtension
{
    private readonly Dictionary<Guid, int> _generaciones = [];
    private readonly HashSet<Guid> _ilegibles = [];

    public List<Guid> Consultados { get; } = [];

    public void Subir(Guid tenantId) => _generaciones[tenantId] = Generacion(tenantId) + 1;

    public void HacerIlegible(Guid tenantId) => _ilegibles.Add(tenantId);

    public void HacerLegible(Guid tenantId) => _ilegibles.Remove(tenantId);

    public Task<int?> LeerAsync(Guid tenantPropietarioId, CancellationToken cancellationToken = default)
    {
        Consultados.Add(tenantPropietarioId);
        return Task.FromResult(_ilegibles.Contains(tenantPropietarioId) ? (int?)null : Generacion(tenantPropietarioId));
    }

    private int Generacion(Guid tenantId) => _generaciones.GetValueOrDefault(tenantId);
}
