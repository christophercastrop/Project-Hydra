using MediatR;

namespace CaeManager.Application.Common;

/// <summary>
/// Hace pasar todo request de MediatR por <see cref="PuertaAccesoDatos"/>,
/// para que dos componentes de Blazor que se inicializan en paralelo no
/// ejecuten dos operaciones a la vez sobre el mismo DbContext scoped (ver el
/// comentario de la puerta para el porqué completo).
///
/// Se ejecuta después de <c>LoggingBehavior</c>. La puerta cubre tanto el
/// manejador como los pasos que acceden a datos antes de invocarlo, entre
/// ellos <c>ConcurrenciaBehavior</c> y <c>AutorizacionEscrituraBehavior</c>.
/// </summary>
public class SerializacionAccesoDatosBehavior<TRequest, TResponse>(PuertaAccesoDatos puerta)
    : IPipelineBehavior<TRequest, TResponse>
    where TRequest : notnull
{
    public Task<TResponse> Handle(
        TRequest request, RequestHandlerDelegate<TResponse> next, CancellationToken cancellationToken)
        => puerta.EjecutarAsync(() => next(cancellationToken), cancellationToken);
}
