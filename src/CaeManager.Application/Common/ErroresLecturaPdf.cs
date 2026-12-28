using CaeManager.Domain.Common;

namespace CaeManager.Application.Common;

/// <summary>
/// Lo que comparten las lecturas de un PDF ajeno (clasificarlo, sacar su texto o sus palabras, situar sus firmas): se hacen
/// en el proceso aparte, con un límite de memoria, de tiempo y de tamaño de respuesta.
/// </summary>
public static class ErroresLecturaPdf
{
    /// <summary>
    /// Leer el PDF pasó de algún límite. Es definitivo para ese archivo: repetirlo da lo mismo, así que quien procesa en
    /// segundo plano no lo reintenta. No tener turno para leer es otra cosa, transitoria:
    /// <see cref="PresupuestoMemoriaAgotadoException"/>.
    /// </summary>
    public const string LimiteSuperado = "LecturaPdf.LimiteSuperado";

    public const string MensajeLimiteSuperado = "Este PDF es demasiado complejo para leerlo automáticamente. Revísalo a mano.";

    /// <summary>
    /// El PDF declara más páginas de las que se pudieron leer. Lo leído no se entrega: quien lo recibiera lo tomaría por el
    /// documento entero. También es definitivo para ese archivo.
    /// </summary>
    public const string PaginasIncompletas = "LecturaPdf.PaginasIncompletas";

    public const string MensajePaginasIncompletas = "No hemos podido leer todas las páginas de este PDF. Revísalo a mano.";

    public static Error DePaginasIncompletas() => Error.Crear(PaginasIncompletas, MensajePaginasIncompletas);

    public static Error DelLimite() => Error.Crear(LimiteSuperado, MensajeLimiteSuperado);
}
