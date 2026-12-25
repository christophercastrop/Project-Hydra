using CaeManager.Domain.Centros;
using CaeManager.Domain.RelacionesEmpresariales;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Centros;

/// <summary>Un Centro con la contratista principal por la que su Empresa entra subcontratada.</summary>
public sealed record CentroConContratistaPrincipal
{
    public required Guid CentroId { get; init; }
    public required Guid ContratistaPrincipalId { get; init; }
}

/// <summary>
/// De qué Clientes empresariales es un Centro (DECISION_LOG, 2026-11-08, «Papel por Centro»): de su titular y, si la
/// Empresa del Centro entra subcontratada, también de la contratista principal, la posición cliente de la Relación
/// Empresarial anclada en <c>Centro.RelacionEmpresarialEntradaId</c>. Las condiciones de la arista son las de la ficha
/// del Centro (<c>ObtenerCentroPorIdQueryHandler</c>): mismo Tenant propietario, proveedora = Empresa del Centro, distinta
/// del titular y vigente; cerrada, no da papel.
///
/// <para>
/// No decide visibilidad: quien llama comprueba antes que ve el Centro y a ese Cliente empresarial.
/// </para>
/// </summary>
public static class ContratistaPrincipalDelCentro
{
    // Se proyecta con inicializador, no con constructor, para que EF pueda seguir filtrando sobre la proyección.
    public static IQueryable<CentroConContratistaPrincipal> ConSuContratistaPrincipal(
        this IQueryable<Centro> centros, IQueryable<RelacionEmpresarial> relaciones) =>
        from centro in centros
        from entrada in relaciones
        where entrada.Id == centro.RelacionEmpresarialEntradaId
            && entrada.TenantId == centro.TenantId
            && entrada.ProveedoraId == centro.EmpresaId
            && entrada.ClienteId != centro.ClienteId
            && entrada.VigenciaHasta == null
        select new CentroConContratistaPrincipal
        {
            CentroId = centro.Id,
            ContratistaPrincipalId = entrada.ClienteId
        };

    /// <summary>Si el Centro es de este Cliente empresarial: su titular o la contratista principal por la que se entra en él.</summary>
    public static async Task<bool> EsDelClienteEmpresarialAsync(
        this Centro centro, Guid clienteEmpresarialId, IQueryable<Centro> centros, IQueryable<RelacionEmpresarial> relaciones,
        CancellationToken cancellationToken) =>
        centro.ClienteId == clienteEmpresarialId
        || await centros.Where(c => c.Id == centro.Id)
            .ConSuContratistaPrincipal(relaciones)
            .AnyAsync(c => c.ContratistaPrincipalId == clienteEmpresarialId, cancellationToken);
}
