using CaeManager.Application.Common;
using CaeManager.Application.Empresas;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Tenants.Encargo;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Inbound.ContratosAcceso.Queries.ObtenerEmpresasContratistas;

/// <summary>Una Empresa contratista elegible en el alta de un contrato de acceso: una Empresa contraparte del Tenant actual.</summary>
public sealed record EmpresaContratistaOpcionDto(Guid Id, string RazonSocial, string? Cif);

/// <summary>
/// Las Empresas contratistas entre las que se elige al dar de alta un contrato de acceso (B-06): las Empresas contraparte
/// (<c>EsPropia = false</c>) sin baja del Tenant actual que el Gestor CAE puede elegir (<see cref="AlcanceEmpresasContratistas"/>).
/// No pasa por <c>ObtenerSubcontratasParaSelectorQuery</c>, que es de Outbound (arista cerrada Inbound a Outbound, ADR-013
/// § 4.3): lee la Empresa del Núcleo directamente.
/// </summary>
[AreaDelEncargo("ContratosAcceso")]
public record ObtenerEmpresasContratistasQuery : IRequest<IReadOnlyList<EmpresaContratistaOpcionDto>>;

/// <summary>
/// Pide la misma capacidad que dar de alta el contrato de acceso (<see cref="CapacidadInbound.GestionarInbound"/>): la lista
/// solo sirve para elegir la Empresa contratista de un alta, y sin esa capacidad sale vacía. Con papel Inbound, solo las
/// contraparte libres (sin rol de Outbound ni Relación Empresarial) y las Empresas contratistas de sus contratos de acceso; con
/// otro papel y una Asignación de Cartera acotada, solo las Empresas de su cartera y las contraparte libres
/// (<see cref="AlcanceEmpresasContratistas"/>): un Cliente empresarial o una Subcontrata fuera de ese conjunto no se nombran aquí,
/// tampoco recién dados de alta y sin ninguna Relación Empresarial (R2-01).
/// El Tenant lo deciden el filtro global de EF y la RLS de <c>Empresas</c>, y además se comprueba aquí contra
/// <see cref="ITenantActual"/>, igual que en el alta (<c>CrearContratoAccesoCommand</c>): sin Tenant resuelto, la lista sale
/// vacía. Aquí no se ignora ningún filtro.
/// </summary>
public class ObtenerEmpresasContratistasQueryHandler(
    IEmpresasQueryContext empresasContext, IContratosAccesoQueryContext contratosContext, IAutorizacionInbound autorizacionInbound,
    IAlcanceDatosService alcanceDatos, ICurrentUserService currentUserService, ITenantActual tenantActual)
    : IRequestHandler<ObtenerEmpresasContratistasQuery, IReadOnlyList<EmpresaContratistaOpcionDto>>
{
    public async Task<IReadOnlyList<EmpresaContratistaOpcionDto>> Handle(
        ObtenerEmpresasContratistasQuery request, CancellationToken cancellationToken)
    {
        if (!await autorizacionInbound.TieneAsync(CapacidadInbound.GestionarInbound, cancellationToken))
            return [];

        // Defensa en profundidad sobre el filtro global y la RLS, como en el alta: sin Tenant resuelto, falla cerrado.
        if (tenantActual.TenantId is not { } tenantId)
            return [];

        var idsElegibles = await AlcanceEmpresasContratistas.IdsElegiblesAsync(
            alcanceDatos, currentUserService, contratosContext.ContratosAcceso, cancellationToken);

        return await AlcanceEmpresasContratistas
            .Elegibles(empresasContext.Empresas, empresasContext.RelacionesEmpresariales, idsElegibles)
            .Where(e => e.TenantId == tenantId)
            .OrderBy(e => e.RazonSocial).ThenBy(e => e.Id)
            .Select(e => new EmpresaContratistaOpcionDto(e.Id, e.RazonSocial, e.Cif))
            .ToListAsync(cancellationToken);
    }
}
