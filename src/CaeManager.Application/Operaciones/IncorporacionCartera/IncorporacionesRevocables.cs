using CaeManager.Domain.Operaciones;

namespace CaeManager.Application.Operaciones.IncorporacionCartera;

/// <summary>
/// Entre las solicitudes aceptadas, el Coordinador CAE puede revocar las que
/// conservan vigente su Asignación de Cartera, según el catálogo.
/// </summary>
internal static class IncorporacionesRevocables
{
    public static async Task<IReadOnlyList<SolicitudIncorporacionCartera>> FiltrarAsync(
        ICatalogoIncorporacionCartera catalogo,
        IReadOnlyList<SolicitudIncorporacionCartera> aceptadas,
        CancellationToken cancellationToken)
    {
        var vigentes = await catalogo.FiltrarCarterasVigentesAsync(
            aceptadas.Where(s => s.AsignacionCarteraId is not null).Select(s => s.AsignacionCarteraId!.Value).ToList(),
            cancellationToken);

        return aceptadas.Where(s => s.AsignacionCarteraId is { } id && vigentes.Contains(id)).ToList();
    }
}
