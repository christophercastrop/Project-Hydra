using System.Collections.Concurrent;

namespace CaeManager.Application.Comunicaciones.LecturaVega;

/// <summary>
/// Recuerda, en memoria del proceso, el último día UTC en que se avisó de que un Tenant propietario alcanzó el tope
/// diario de la lectura por Vega en segundo plano. Singleton: <see cref="LecturaVegaAdjuntosEntrantesService"/> es scoped
/// (un ámbito por Tenant y ciclo de un minuto) y sin este estado repetiría el aviso en cada ciclo. Una entrada por Tenant,
/// que se sobrescribe al cambiar de día: no crece con el tiempo.
///
/// <para>
/// Límite: el estado es por réplica. Tras una conmutación de líder, la réplica nueva avisa una vez más ese día.
/// </para>
/// </summary>
public sealed class AvisosTopeLecturaVegaAdjunto
{
    private readonly ConcurrentDictionary<Guid, DateOnly> _ultimoAviso = new();

    /// <summary><c>true</c> solo la primera vez que se pide para ese Tenant y día; después, <c>false</c> hasta otro día.</summary>
    public bool PrimeraVez(Guid tenantId, DateOnly dia)
    {
        while (true)
        {
            if (!_ultimoAviso.TryGetValue(tenantId, out var anterior))
            {
                if (_ultimoAviso.TryAdd(tenantId, dia))
                    return true;
                continue;
            }

            if (anterior >= dia)
                return false;
            if (_ultimoAviso.TryUpdate(tenantId, dia, anterior))
                return true;
        }
    }
}
