using CaeManager.Infrastructure.Autenticacion;

namespace CaeManager.Web.Tests;

/// <summary>
/// La política de la extensión por Tenant propietario, en memoria (#2294). Un Tenant sin entrada está en la generación 0
/// con el plazo de inactividad por defecto (el máximo admitido, para no acortar las marcas de los tests que no lo
/// fijan); uno marcado como ilegible devuelve <c>null</c>. Registra qué Tenant se consultó para comprobar que es el
/// propietario de la cuenta y no otro.
/// </summary>
internal sealed class GeneracionPoliticaExtensionFalsa : IGeneracionPoliticaExtension
{
    public const int MinutosPorDefecto = CaeManager.Domain.Configuracion.ParametroSistema.MaximoMinutosInactividadSesion;

    private readonly Dictionary<Guid, int> _generaciones = [];
    private readonly Dictionary<Guid, int> _minutos = [];
    private readonly HashSet<Guid> _ilegibles = [];

    public List<Guid> Consultados { get; } = [];

    public void Subir(Guid tenantId) => _generaciones[tenantId] = _generaciones.GetValueOrDefault(tenantId) + 1;

    /// <summary>Fija el plazo vigente en la base del Tenant, sin tocar la generación.</summary>
    public void FijarMinutos(Guid tenantId, int minutos) => _minutos[tenantId] = minutos;

    public void HacerIlegible(Guid tenantId) => _ilegibles.Add(tenantId);

    public void HacerLegible(Guid tenantId) => _ilegibles.Remove(tenantId);

    public Task<PoliticaExtensionVigente?> LeerAsync(Guid tenantPropietarioId, CancellationToken cancellationToken = default)
    {
        Consultados.Add(tenantPropietarioId);
        return Task.FromResult(_ilegibles.Contains(tenantPropietarioId)
            ? null
            : new PoliticaExtensionVigente(
                _generaciones.GetValueOrDefault(tenantPropietarioId),
                _minutos.GetValueOrDefault(tenantPropietarioId, MinutosPorDefecto)));
    }
}
