namespace CaeManager.Application.Common;

/// <summary>Acota una sola relectura al equipo cubierto por el bloqueo de cartera de la transacción.</summary>
public sealed class EquipoBloqueado(IReadOnlySet<Guid> cuentasBloqueadas)
{
    public bool HayIncorporaciones { get; private set; }

    public IReadOnlyList<Guid> Acotar(IReadOnlyList<Guid> miembrosActuales)
    {
        var cubiertos = miembrosActuales.Where(cuentasBloqueadas.Contains).ToList();
        HayIncorporaciones = cubiertos.Count != miembrosActuales.Count;
        return cubiertos;
    }
}
