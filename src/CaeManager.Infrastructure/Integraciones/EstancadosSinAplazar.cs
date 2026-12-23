namespace CaeManager.Infrastructure.Integraciones;

/// <summary>
/// Los eventos estancados de un proveedor que no se pudieron recuperar ni aplazar, por Tenant propietario y empezando por el
/// que hace más que se intentó. Su marca de inicio no ha cambiado, así que en la base siguen siendo los más antiguos: sin
/// recordarlos ocuparían todos los ciclos y los demás no se intentarían nunca.
///
/// Solo decide el orden, por eso basta con la memoria: si el proceso se reinicia o lidera otra réplica, se vuelve a aprender.
/// Cada servicio de ingesta tiene la suya, que dura lo que él y solo toca su ciclo, de uno en uno.
/// </summary>
internal sealed class EstancadosSinAplazar
{
    private readonly Dictionary<Guid, List<Guid>> _porTenant = [];

    public IReadOnlyList<Guid> Del(Guid tenantId) => _porTenant.TryGetValue(tenantId, out var suyos) ? [.. suyos] : [];

    public void ConservarSolo(Guid tenantId, IReadOnlyCollection<Guid> siguenEstancados)
    {
        if (!_porTenant.TryGetValue(tenantId, out var suyos))
            return;
        var siguen = siguenEstancados.ToHashSet();
        suyos.RemoveAll(id => !siguen.Contains(id));
        if (suyos.Count == 0)
            _porTenant.Remove(tenantId);
    }

    /// <summary>
    /// Ya se recuperó o se aplazó: si vuelve a darse por estancado, su sitio lo da la marca de inicio que tenga entonces. De
    /// seguir aquí, los que se aplazan siempre ocuparían los ciclos por delante de otros que hace más que esperan.
    /// </summary>
    public void Olvidar(Guid tenantId, Guid eventoId)
    {
        if (_porTenant.TryGetValue(tenantId, out var suyos) && suyos.Remove(eventoId) && suyos.Count == 0)
            _porTenant.Remove(tenantId);
    }

    public void MandarAlFinal(Guid tenantId, Guid eventoId)
    {
        if (!_porTenant.TryGetValue(tenantId, out var suyos))
            _porTenant[tenantId] = suyos = [];
        suyos.Remove(eventoId);
        suyos.Add(eventoId);
    }
}
