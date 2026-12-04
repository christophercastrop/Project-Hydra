using CaeManager.Application.Empresas;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Centros;

/// <summary>
/// Nombre y Cliente empresarial de unos Centros en una sola ida (R-09), para las colas que enseñan un Centro con su Cliente.
/// <c>Centro.ClienteId</c> repunta contra Empresas desde F3b: el Cliente es una Empresa contraparte. El left join conserva el
/// Centro aunque su Cliente no se vea (filtro de Tenant, RLS): se queda con <see cref="Fila.ClienteId"/> a <c>null</c>, igual
/// que con la lectura aparte de nombres y el join interno de Clientes que sustituye. Un Centro que no se ve no tiene fila.
/// </summary>
public static class NombreYClienteDeCentros
{
    public sealed record Fila(string Nombre, Guid? ClienteId, string? ClienteNombre);

    public static async Task<Dictionary<Guid, Fila>> LeerAsync(
        ICentrosQueryContext centrosContext, IEmpresasQueryContext empresasContext, List<Guid> centroIds,
        CancellationToken cancellationToken) =>
        (await (
            from centro in centrosContext.Centros
            where centroIds.Contains(centro.Id)
            join cliente in empresasContext.Empresas on centro.ClienteId equals cliente.Id into clientesDelCentro
            from cliente in clientesDelCentro.DefaultIfEmpty()
            select new
            {
                centro.Id,
                centro.Nombre,
                ClienteId = cliente == null ? (Guid?)null : cliente.Id,
                ClienteNombre = cliente == null ? null : cliente.RazonSocial
            })
            .ToListAsync(cancellationToken))
        .ToDictionary(c => c.Id, c => new Fila(c.Nombre, c.ClienteId, c.ClienteNombre));
}
