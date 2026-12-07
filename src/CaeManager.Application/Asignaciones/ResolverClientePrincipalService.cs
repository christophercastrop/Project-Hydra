using CaeManager.Application.Centros;
using CaeManager.Application.Empresas;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Asignaciones;

public record ClientePrincipalTrabajador(Guid CentroId, string CentroNombre, Guid ClienteId, string ClienteNombre);

/// <summary>
/// Atribuye una alerta de vigencia o una revisión IA al Centro de Trabajo de la Asignación
/// activa más reciente entre los Centros visibles y a su Empresa titular. Una lista
/// de Centros <c>null</c> admite todos los Centros que devuelve el contexto.
///
/// Sin Asignación activa a un Centro visible, el Trabajador queda sin entrada en el
/// diccionario. La alerta o revisión visible se conserva sin esta atribución.
/// </summary>
public interface IResolverClientePrincipalService
{
    Task<IReadOnlyDictionary<Guid, ClientePrincipalTrabajador>> ResolverPorTrabajadorAsync(
        IReadOnlyCollection<Guid> trabajadorIds, IReadOnlyList<Guid>? centroIdsVisibles,
        CancellationToken cancellationToken = default);
}

public class ResolverClientePrincipalService(
    IAsignacionesQueryContext asignacionesContext, ICentrosQueryContext centrosContext, IEmpresasQueryContext empresasContext)
    : IResolverClientePrincipalService
{
    public async Task<IReadOnlyDictionary<Guid, ClientePrincipalTrabajador>> ResolverPorTrabajadorAsync(
        IReadOnlyCollection<Guid> trabajadorIds, IReadOnlyList<Guid>? centroIdsVisibles,
        CancellationToken cancellationToken = default)
    {
        if (trabajadorIds.Count == 0 || centroIdsVisibles is { Count: 0 })
            return new Dictionary<Guid, ClientePrincipalTrabajador>();

        var filas = await (
            from asignacion in asignacionesContext.Asignaciones
            where asignacion.FechaBaja == null && trabajadorIds.Contains(asignacion.TrabajadorId)
            where centroIdsVisibles == null || centroIdsVisibles.Contains(asignacion.CentroId)
            join centro in centrosContext.Centros on asignacion.CentroId equals centro.Id
            // F3b — ClienteId ahora repunta contra Empresas.
            join cliente in empresasContext.Empresas on centro.ClienteId equals cliente.Id
            select new
            {
                asignacion.TrabajadorId,
                asignacion.FechaAlta,
                CentroId = centro.Id,
                CentroNombre = centro.Nombre,
                ClienteId = cliente.Id,
                ClienteNombre = cliente.RazonSocial
            })
            .ToListAsync(cancellationToken);

        return filas
            .GroupBy(f => f.TrabajadorId)
            .ToDictionary(
                g => g.Key,
                g =>
                {
                    var principal = g.OrderByDescending(f => f.FechaAlta).ThenByDescending(f => f.CentroId).First();
                    return new ClientePrincipalTrabajador(principal.CentroId, principal.CentroNombre, principal.ClienteId, principal.ClienteNombre);
                });
    }
}
