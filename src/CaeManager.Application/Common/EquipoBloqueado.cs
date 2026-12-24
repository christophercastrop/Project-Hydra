namespace CaeManager.Application.Common;

/// <summary>Acota una relectura al equipo cubierto por el bloqueo de cartera de la transacción.</summary>
/// <param name="cuenta">La cuenta que tomó el bloqueo, o null si no había ninguna.</param>
/// <param name="cuentasBloqueadas">Las cuentas cuya cartera quedó retenida.</param>
public sealed class EquipoBloqueado(Guid? cuenta, IReadOnlySet<Guid> cuentasBloqueadas)
{
    /// <summary>Indica si el bloqueo lo tomó esa cuenta: las cuentas retenidas son las de su equipo, no las del de otra.</summary>
    public bool LoTomo(Guid usuarioId) => cuenta == usuarioId;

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
