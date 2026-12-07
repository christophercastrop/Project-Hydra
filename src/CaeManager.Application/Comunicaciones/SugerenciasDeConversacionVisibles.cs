using CaeManager.Application.Common;

namespace CaeManager.Application.Comunicaciones;

/// <summary>Reglas de cartera compartidas por la fila y el detalle de una conversación.</summary>
internal static class SugerenciasDeConversacionVisibles
{
    public static Task<bool> VisitaVisibleAsync(Guid? centroId, CarteraEnMemoria cartera, CancellationToken cancellationToken) =>
        centroId is { } id ? cartera.CentroVisibleAsync(id, cancellationToken) : Task.FromResult(true);

    public static Task<bool> GestionVisibleAsync(Guid? trabajadorId, CarteraEnMemoria cartera, CancellationToken cancellationToken) =>
        trabajadorId is { } id ? cartera.TrabajadorVisibleAsync(id, cancellationToken) : Task.FromResult(true);

    // Un ítem pendiente nuevo impide marcar el mensaje como ruido aunque el Trabajador quede fuera de cartera.
    public static bool TieneSoloRepeticionesPendientes(IEnumerable<bool> repeticionesPendientes, bool tienePendientesVisibles) =>
        tienePendientesVisibles && repeticionesPendientes.All(esRepeticion => esRepeticion);
}
