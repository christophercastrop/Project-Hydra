using CaeManager.Application.Cumplimiento.AceptacionContractual;
using CaeManager.Application.Cumplimiento.Queries.ObtenerEstadoAceptacionTerminos;
using MediatR;

namespace CaeManager.Web.Features.Cumplimiento;

/// <summary>
/// Las dos ventanas obligatorias de la entrada (términos personales y documentos contractuales), para quien tiene que esperar
/// a que se cierren antes de enseñar la suya. Cada una dice en qué está dentro de este circuito: la que aún no ha terminado su
/// primera consulta cuenta como abierta, y la que bloquea por un fallo, también. Preguntar solo a la base no basta: puede
/// responder que no queda nada (otra pestaña aceptó, o su consulta no falló) con la ventana todavía en pantalla.
/// </summary>
public sealed class VentanasObligatorias(IMediator mediator)
{
    private readonly HashSet<object> _abiertas = new(ReferenceEqualityComparer.Instance);

    /// <summary>Una de las dos se ha abierto o se ha cerrado.</summary>
    public event Action? Cambio;

    public bool HayAbierta => _abiertas.Count > 0;

    /// <summary>La llama cada ventana tras pintarse. Repetir el mismo estado no avisa.</summary>
    public void Marcar(object ventana, bool abierta)
    {
        if (abierta ? _abiertas.Add(ventana) : _abiertas.Remove(ventana))
            Cambio?.Invoke();
    }

    public async Task<bool> QuedaAlgunaAsync() =>
        HayAbierta
        || await mediator.Send(new ObtenerEstadoAceptacionTerminosQuery())
        || (await mediator.Send(new ObtenerAceptacionesContractualesPendientesQuery())).Count > 0;
}
