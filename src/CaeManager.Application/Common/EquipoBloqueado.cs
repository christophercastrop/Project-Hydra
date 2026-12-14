namespace CaeManager.Application.Common;

/// <summary>Acota una sola relectura al equipo cubierto por el bloqueo de cartera de la transacción.</summary>
public sealed class EquipoBloqueado(IReadOnlySet<Guid> cuentasBloqueadas)
{
    /// <summary>
    /// Indica si <see cref="Acotar"/> excluyó a algún miembro actual por no estar bloqueado en este intento.
    /// No comprueba si su Asignación de Cartera habría dado visibilidad.
    /// </summary>
    public bool HayIncorporaciones { get; private set; }

    public IReadOnlyList<Guid> Acotar(IReadOnlyList<Guid> miembrosActuales)
    {
        var cubiertos = miembrosActuales.Where(cuentasBloqueadas.Contains).ToList();
        HayIncorporaciones = cubiertos.Count != miembrosActuales.Count;
        return cubiertos;
    }
}
