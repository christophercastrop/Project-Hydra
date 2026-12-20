using CaeManager.Application.Cumplimiento.AceptacionContractual;
using CaeManager.Application.Cumplimiento.Queries.ObtenerEstadoAceptacionTerminos;
using MediatR;

namespace CaeManager.Web.Features.Cumplimiento;

/// <summary>
/// El turno de las ventanas que salen solas al entrar, para que nunca se vean dos a la vez: primero las dos obligatorias
/// (términos personales y documentos contractuales), después la opcional del primer acceso y, cuando no queda ninguna, los avisos
/// de la página. Cada una dice en qué está dentro de este circuito: la que aún no sabe si tiene algo que enseñar cuenta como
/// abierta, y la obligatoria que bloquea por un fallo, también. Preguntar solo a la base no basta: puede responder que no queda
/// nada (otra pestaña aceptó, o su consulta no falló) con la ventana todavía en pantalla.
/// </summary>
public sealed class VentanasObligatorias(IMediator mediator)
{
    // Cada ventana abierta y si es obligatoria.
    private readonly Dictionary<object, bool> _abiertas = new(ReferenceEqualityComparer.Instance);

    /// <summary>Una ventana se ha abierto o se ha cerrado.</summary>
    public event Action? Cambio;

    /// <summary>Queda en pantalla alguna de las dos obligatorias.</summary>
    public bool HayObligatoria => _abiertas.ContainsValue(true);

    /// <summary>Queda cualquiera, también la opcional: un aviso de la página espera.</summary>
    public bool HayAlguna => _abiertas.Count > 0;

    /// <summary>La llama cada ventana al empezar a consultar y tras pintarse. Repetir el mismo estado no avisa.</summary>
    public void Marcar(object ventana, bool abierta, bool obligatoria = true)
    {
        if (abierta ? _abiertas.TryAdd(ventana, obligatoria) : _abiertas.Remove(ventana))
            Cambio?.Invoke();
    }

    /// <summary>
    /// No consta que lo obligatorio esté resuelto y no hay ventana que lo resuelva: en esta carga de página ya no sale ninguna
    /// opcional ni ningún aviso. Nadie retira esta marca; la siguiente carga vuelve a mirar.
    /// </summary>
    public void CerrarPasoEnEstaCarga() => Marcar(this, abierta: true);

    public async Task<bool> QuedaAlgunaObligatoriaAsync()
    {
        if (HayObligatoria)
            return true;
        try
        {
            if (!await mediator.Send(new ObtenerEstadoAceptacionTerminosQuery())
                && (await mediator.Send(new ObtenerAceptacionesContractualesPendientesQuery())).Count == 0)
                return false;
        }
        catch (Exception)
        {
            CerrarPasoEnEstaCarga();
            throw;
        }

        // Si entretanto se ha abierto una, al cerrarse se vuelve a preguntar.
        if (!HayObligatoria)
            CerrarPasoEnEstaCarga();
        return true;
    }
}
