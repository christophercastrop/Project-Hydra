using CaeManager.Application.Common;
using CaeManager.Domain.Inbound.ControlAcceso;

namespace CaeManager.Application.Inbound.ControlAcceso;

internal static class CentrosDeBajaDePorteria
{
    public static async Task<Dictionary<Guid, string>> GestionablesAsync(
        IUsuarioControlAccesoCentroRepository repositorio, IAlcanceDatosService alcanceDatos,
        IReadOnlyCollection<Guid> pendientes, CancellationToken cancellationToken)
    {
        if (pendientes.Count == 0 || AmbitoComunicacionesSoloInbound.Activo
            || !await alcanceDatos.OperaDesdeElLadoDeGestionAsync(cancellationToken))
            return [];

        // Como en RestaurarCentro, la lista de Centros vigentes no sirve para decidir sobre una baja.
        var bajas = await repositorio.CentrosDeBajaAsignadosAsync(pendientes, cancellationToken);
        if (bajas.Count == 0)
            return [];

        var tenantEntero = await alcanceDatos.AlcanzaElTenantEnteroAsync(cancellationToken);
        var visibles = new Dictionary<Guid, string>();
        foreach (var (id, centro) in bajas)
            if (tenantEntero || await alcanceDatos.ClienteVisibleAsync(centro.ClienteEmpresarialId, cancellationToken))
                visibles.Add(id, centro.Nombre);

        return visibles;
    }
}
