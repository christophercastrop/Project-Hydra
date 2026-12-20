using System.Globalization;

namespace CaeManager.Application.Common;

/// <summary>
/// Con qué contexto de ejecución se entrega un aviso en vivo a quien se suscribió: ninguno de los <see cref="AsyncLocal{T}"/>
/// de quien publica (<see cref="AmbitoTenantExplicito"/>, la petición HTTP de otra persona, los demás ámbitos), porque la
/// relectura del suscriptor se autoriza con lo suyo. Conserva solo el idioma que tenía al suscribirse.
///
/// <para>
/// No usa el contexto completo de la suscripción: la caché de estado se suscribe en mitad de una lectura, que puede ir dentro
/// de un ámbito que ya habrá terminado cuando llegue el aviso.
/// </para>
/// </summary>
public sealed class ContextoDeSuscriptor
{
    private static readonly ExecutionContext Limpio = CapturarLimpio();

    private readonly CultureInfo _cultura = CultureInfo.CurrentCulture;
    private readonly CultureInfo _culturaUi = CultureInfo.CurrentUICulture;

    /// <summary>Llama a <paramref name="entregar"/> en el mismo hilo. El contexto de quien publica queda como estaba al volver.</summary>
    public void Ejecutar(Action entregar) => ExecutionContext.Run(Limpio, _ =>
    {
        CultureInfo.CurrentCulture = _cultura;
        CultureInfo.CurrentUICulture = _culturaUi;
        entregar();
    }, null);

    /// <summary>
    /// El contexto por defecto del proceso, leído en un hilo propio que no hereda nada de quien lo pide (<c>UnsafeStart</c>).
    /// Con <c>Task.Run</c> no vale: al esperarla puede ejecutarse en el mismo hilo, y con el flujo suprimido la captura es nula.
    /// </summary>
    private static ExecutionContext CapturarLimpio()
    {
        ExecutionContext? limpio = null;
        var hilo = new Thread(() => limpio = ExecutionContext.Capture()) { IsBackground = true };
        hilo.UnsafeStart();
        hilo.Join();
        return limpio ?? throw new InvalidOperationException("No hay contexto de ejecución por defecto.");
    }
}
