namespace CaeManager.Infrastructure.Coordinacion;

/// <summary>
/// Espera entre ciclos de un sondeo de cola con retroceso exponencial acotado (R-16 del inventario de rendimiento).
/// Mientras un ciclo encuentra trabajo, la espera es <see cref="IntervaloBase"/>; cada ciclo seguido sin trabajo la
/// duplica hasta <see cref="Tope"/>; el primer ciclo con trabajo la devuelve a la base.
///
/// <para>
/// <b>Por qué.</b> Cada ciclo de un consumidor de cola recorre todos los Tenants activos con varias consultas por Tenant
/// (cada una abre su conexión con el <c>set_config</c> del contexto RLS) y además toma y suelta el cerrojo de líder. Con
/// la cola vacía eso es coste puro, proporcional al número de Tenants y a la frecuencia del sondeo.
/// </para>
///
/// <para>
/// <b>Latencia máxima añadida.</b> El trabajo que llega con la cola en reposo espera como mucho <see cref="Tope"/>
/// (antes, <see cref="IntervaloBase"/>), más lo que tarde el ciclo: el retroceso añade como mucho
/// <c>Tope - IntervaloBase</c>. Ese mismo tope acota cuánto tarda una réplica que no es líder en tomar el relevo de
/// una que cayó. No cambia cómo se recorren los Tenants ni con qué identidad: solo cuándo empieza el ciclo siguiente.
/// </para>
///
/// <para>No es seguro para hilos: lo usa un único bucle de sondeo.</para>
/// </summary>
public sealed class RetrocesoSondeo
{
    private TimeSpan _esperaSinTrabajo;

    public RetrocesoSondeo(TimeSpan intervaloBase, TimeSpan tope)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(intervaloBase, TimeSpan.Zero);
        ArgumentOutOfRangeException.ThrowIfLessThan(tope, intervaloBase);

        IntervaloBase = intervaloBase;
        Tope = tope;
        _esperaSinTrabajo = intervaloBase;
    }

    public TimeSpan IntervaloBase { get; }

    public TimeSpan Tope { get; }

    /// <summary>
    /// La espera hasta el ciclo siguiente según si este encontró trabajo. Sin trabajo, la secuencia es base, 2·base,
    /// 4·base… hasta el tope; con trabajo, la base, y la secuencia vuelve a empezar.
    /// </summary>
    public TimeSpan Siguiente(bool huboTrabajo)
    {
        if (huboTrabajo)
        {
            _esperaSinTrabajo = IntervaloBase;
            return IntervaloBase;
        }

        var espera = _esperaSinTrabajo;
        var doble = _esperaSinTrabajo + _esperaSinTrabajo;
        _esperaSinTrabajo = doble < Tope ? doble : Tope;
        return espera;
    }
}
