namespace CaeManager.Application.Common;

/// <summary>
/// El equipo cubierto por el bloqueo de la transacción en curso (<see cref="IBloqueoAccesoEfectivo"/>), para el ámbito
/// efectivo que resuelva dentro del marco la cuenta que tomó el bloqueo; el de cualquier otra no cambia. Un Gestor CAE que se
/// incorpora al equipo del Coordinador CAE después de tomar el bloqueo no está retenido: su Asignación de Cartera podría
/// retirarse antes de confirmar, así que dentro del marco no da acceso.
///
/// <para>
/// Solo estrecha. Quien lo fija descarta lo memoizado al entrar y al salir (<see cref="MemoriasDeAutorizacion.Descartar"/>): el
/// ámbito efectivo que se resuelve dentro se memoiza ya acotado.
/// </para>
/// </summary>
public static class AmbitoEquipoBloqueado
{
    private static readonly AsyncLocal<Marco?> Marcos = new();

    /// <summary>El equipo del marco todavía abierto, o null fuera de él.</summary>
    public static EquipoBloqueado? Actual => Marcos.Value is { Vigente: true } marco ? marco.Equipo : null;

    /// <summary>Fija el equipo para el flujo actual. Al liberar restaura el anterior.</summary>
    public static IDisposable Fijar(EquipoBloqueado equipo)
    {
        var anterior = Marcos.Value;
        var marco = new Marco(equipo);
        Marcos.Value = marco;
        return new Cierre(marco, anterior);
    }

    private sealed class Marco(EquipoBloqueado equipo)
    {
        public EquipoBloqueado Equipo { get; } = equipo;
        public bool Vigente { get; set; } = true;
    }

    private sealed class Cierre(Marco marco, Marco? anterior) : IDisposable
    {
        public void Dispose()
        {
            marco.Vigente = false;
            Marcos.Value = anterior;
        }
    }
}