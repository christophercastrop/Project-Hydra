using CaeManager.Domain.Common;

namespace CaeManager.Application.Common;

/// <summary>
/// Ejecuta una operación de varios guardados como una sola transacción de base de datos.
///
/// Existe para los Commands que escriben con más de un <c>SaveChangesAsync</c> —o con
/// uno propio y otro que hace Identity por dentro— y no pueden quedarse a medias: si
/// la operación devuelve un <see cref="Result"/> fallido o lanza, no queda nada escrito
/// y el contexto de persistencia se vacía, para que el siguiente Command del mismo
/// circuito no guarde los restos (ver <see cref="IDescarteCambiosPendientes"/>).
///
/// La implementación va envuelta en la estrategia de ejecución del contexto: con
/// reintentos activados, una transacción abierta a mano sin ella se rechaza. Por eso la
/// operación puede ejecutarse más de una vez y tiene que leer lo que necesite dentro.
/// Cada intento empieza con el alcance de datos sin memoizar (<see cref="IInvalidadorAlcance"/>):
/// lo que la operación autorice con <see cref="IAlcanceDatosService"/> se resuelve de nuevo
/// en el reintento, y una Asignación de Cartera revocada entre intentos ya no vale. Empieza
/// también sin las lecturas memoizadas del ámbito (<see cref="IMemoPorContexto"/>, p. ej. los
/// umbrales de <c>ParametrosSistema</c>): el reintento no calcula con lo leído en el intento deshecho.
///
/// Si ya hay una transacción abierta en el contexto, la operación se une a ella y no se
/// confirma ni se deshace aquí: lo decide quien la abrió, que tiene que deshacer cuando
/// la operación de dentro devuelva un fallo.
/// </summary>
public interface ITransaccionDeComando
{
    Task<Result> EjecutarAsync(Func<CancellationToken, Task<Result>> operacion, CancellationToken cancellationToken = default);

    /// <summary>
    /// La operación guarda una fila nueva de auditoría en cada intento. Si se pierde la respuesta del COMMIT
    /// propio, comprueba la transacción y esa fila incluso en el último intento. Solo repite tras una reversión.
    /// Si no puede determinar el resultado, lanza <see cref="ConfirmacionDeComandoInciertaException"/>.
    /// Sin esa fila rastreada por EF (una escritura hecha por funciones SQL) un COMMIT sin respuesta no se atribuye: no
    /// repite y lanza la misma excepción, aunque el cambio se haya guardado.
    /// Si hay una transacción exterior, la confirmación y sus reintentos corresponden a quien la abrió.
    /// </summary>
    Task<Result> EjecutarConRecuperacionAsync(Func<CancellationToken, Task<Result>> operacion, CancellationToken cancellationToken = default)
        => EjecutarAsync(operacion, cancellationToken);
}

/// <summary>La operación pudo confirmarse. Hay que consultar el estado antes de decidir de nuevo.</summary>
public sealed class ConfirmacionDeComandoInciertaException(Exception causa)
    : Exception("No se pudo determinar si el comando se confirmó.", causa);
