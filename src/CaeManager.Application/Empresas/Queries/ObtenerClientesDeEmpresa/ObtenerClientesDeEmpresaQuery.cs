using CaeManager.Application.Common;
using CaeManager.Application.Tenants.Encargo;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Empresas.Queries.ObtenerClientesDeEmpresa;

/// <summary>
/// Respalda la pestaña "Clientes" del Context Workspace de Empresa — mismo
/// criterio que <c>ObtenerEmpresasDeClienteQuery</c>, en la dirección
/// contraria.
/// </summary>
[AreaDelEncargo("Empresas")]
public record ObtenerClientesDeEmpresaQuery(Guid EmpresaId) : IRequest<IReadOnlyList<ClienteDeEmpresaDto>>;

public record ClienteDeEmpresaDto(Guid Id, string RazonSocial, string? Cif);

/// <summary>
/// Exige permiso de gestión sobre la Empresa proveedora (REC-153) y devuelve solo los
/// Clientes empresariales vigentes visibles para el usuario, con el mismo criterio que
/// <c>EditarEmpresaCommand</c>. Una lista de visibilidad nula indica acceso total.
/// El discriminador legacy <c>EsCritico != null</c> excluye a las Empresas propias
/// que figuran como contraparte en una Relación Empresarial con una Empresa subcontratista.
/// </summary>
public class ObtenerClientesDeEmpresaQueryHandler(IEmpresasQueryContext empresasContext, IAlcanceDatosService alcanceDatos)
    : IRequestHandler<ObtenerClientesDeEmpresaQuery, IReadOnlyList<ClienteDeEmpresaDto>>
{
    public async Task<IReadOnlyList<ClienteDeEmpresaDto>> Handle(
        ObtenerClientesDeEmpresaQuery request, CancellationToken cancellationToken)
    {
        if (!await alcanceDatos.EmpresaParaGestionVisibleAsync(request.EmpresaId, cancellationToken))
            return [];

        var clientes = ClientesVigentesDeEmpresas.De(empresasContext, [request.EmpresaId]);
        var clientesVisibles = await alcanceDatos.ObtenerClienteIdsVisiblesAsync(cancellationToken);
        if (clientesVisibles is not null)
            clientes = clientes.Where(c => clientesVisibles.Contains(c.ClienteEmpresarialId));

        return await clientes
            .OrderBy(f => f.RazonSocial)
            .Select(f => new ClienteDeEmpresaDto(f.ClienteEmpresarialId, f.RazonSocial, f.Cif))
            .ToListAsync(cancellationToken);
    }
}

/// <summary>Un Cliente empresarial al que una Empresa presta servicio en una Relación Empresarial vigente.</summary>
internal sealed class ClienteVigenteDeEmpresa
{
    public Guid EmpresaId { get; init; }
    public Guid ClienteEmpresarialId { get; init; }
    public string RazonSocial { get; init; } = string.Empty;
    public string? Cif { get; init; }
}

/// <summary>
/// Predicado de «a quién presta servicio esta Empresa»: Relación Empresarial vigente en la que la
/// Empresa es la proveedora y la contraparte es un Cliente empresarial real (<c>EsCritico != null</c>; ver
/// el comentario del handler de arriba). Lo llaman el handler de arriba (la pestaña «Clientes» de Empresa 360) y
/// el filtro y la agrupación «Por Cliente» de /empresas (<c>ObtenerEmpresasQueryHandler</c>). NO aplica alcance:
/// el llamador acota antes con el alcance de GESTIÓN de las Empresas (REC-153). Proyecta a una clase con inicializador, no a un record
/// con constructor, para que EF pueda ordenar después de la proyección.
/// </summary>
internal static class ClientesVigentesDeEmpresas
{
    public static IQueryable<ClienteVigenteDeEmpresa> De(IEmpresasQueryContext empresasContext, IReadOnlyCollection<Guid> empresaIds) =>
        Todas(empresasContext).Where(c => empresaIds.Contains(c.EmpresaId));

    /// <summary>
    /// El mismo predicado sin acotar las Empresas, para quien lo usa como subconsulta correlacionada (el filtro y
    /// la agrupación por Cliente del listado de Empresas). Con más razón que <see cref="De"/>: NO aplica alcance,
    /// y el llamador lo acota antes con el de GESTIÓN de las Empresas y el de lectura de los Clientes.
    /// </summary>
    public static IQueryable<ClienteVigenteDeEmpresa> Todas(IEmpresasQueryContext empresasContext) =>
        from r in empresasContext.RelacionesEmpresariales
        where r.VigenciaHasta == null
        join cliente in empresasContext.Empresas.Where(e => e.EsCritico != null)
            on r.ClienteId equals cliente.Id
        select new ClienteVigenteDeEmpresa
        {
            EmpresaId = r.ProveedoraId,
            ClienteEmpresarialId = cliente.Id,
            RazonSocial = cliente.RazonSocial,
            Cif = cliente.Cif,
        };
}
