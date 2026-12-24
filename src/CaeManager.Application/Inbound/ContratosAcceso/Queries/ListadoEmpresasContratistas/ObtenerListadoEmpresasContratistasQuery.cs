using CaeManager.Application.Common;
using CaeManager.Application.Empresas;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Domain.Inbound.ContratosAcceso;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Inbound.ContratosAcceso.Queries.ListadoEmpresasContratistas;

/// <summary>Datos de la ficha de una Empresa contratista en la lista del Cliente empresarial.</summary>
public record EmpresaContratistaListadoDto(
    Guid Id, string RazonSocial, string? Cif, string? Cnae, string? OrganizacionSpa);

/// <summary>
/// Las Empresas contratistas de quien mira: las que participan en algún contrato de acceso de su Asignación de Cartera y las
/// Empresas contraparte libres (<see cref="AlcanceEmpresasContratistas"/>). No usa la excepción de lectura A-2 del selector de
/// alta, que no vale para la lista ni la ficha, y no ofrece Clientes empresariales ni Subcontratas de Outbound sin contrato de
/// acceso visible, aunque la Asignación de Cartera las vea. Solo desde el lado de gestión.
/// </summary>
[AreaDelEncargo("ContratosAcceso")]
public record ObtenerListadoEmpresasContratistasQuery : IRequest<IReadOnlyList<EmpresaContratistaListadoDto>>;

public class ObtenerListadoEmpresasContratistasQueryHandler(
    IContratosAccesoQueryContext contratosContext,
    IEmpresasQueryContext empresasContext,
    IAlcanceDatosService alcanceDatos,
    IAutorizacionInbound autorizacionInbound,
    ITenantActual tenantActual)
    : IRequestHandler<ObtenerListadoEmpresasContratistasQuery, IReadOnlyList<EmpresaContratistaListadoDto>>
{
    public async Task<IReadOnlyList<EmpresaContratistaListadoDto>> Handle(
        ObtenerListadoEmpresasContratistasQuery request, CancellationToken cancellationToken)
    {
        if (!await autorizacionInbound.TieneAsync(CapacidadInbound.LeerInbound, cancellationToken)
            || !await alcanceDatos.OperaDesdeElLadoDeGestionAsync(cancellationToken))
            return [];

        // Defensa en profundidad sobre el filtro global y la RLS, como en el selector: sin Tenant resuelto, falla cerrado.
        if (tenantActual.TenantId is not { } tenantId)
            return [];

        var visibles = await ContratoAccesoAutorizacion.VisiblesAsync(
            contratosContext.ContratosAcceso.AsNoTracking(), alcanceDatos, cancellationToken);
        var conContratoVisible = await visibles.Where(c => c.TenantId == tenantId).SelectMany(c => c.Participaciones)
            .Where(p => p.Estado == EstadoParticipacionContrato.Activa)
            .Select(p => p.EmpresaContratistaId).Distinct().ToListAsync(cancellationToken);

        return await AlcanceEmpresasContratistas
            .Elegibles(empresasContext.Empresas.AsNoTracking(), empresasContext.RelacionesEmpresariales, conContratoVisible)
            .Where(e => e.TenantId == tenantId)
            .OrderBy(e => e.RazonSocial)
            .Select(e => new EmpresaContratistaListadoDto(e.Id, e.RazonSocial, e.Cif, e.Cnae, e.OrganizacionSpa))
            .ToListAsync(cancellationToken);
    }
}
