using CaeManager.Application.Common;
using CaeManager.Application.Empresas;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Domain.Inbound.ContratosAcceso;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Inbound.ContratosAcceso.Queries.ListadoEmpresasContratistas;

/// <summary>
/// Datos de la ficha de una Empresa contratista en la lista del Cliente empresarial. Con <paramref name="RazonSocial"/> nula,
/// quien mira ve sus contratos pero no sus datos (R1-06): la pantalla dice «Empresa no disponible».
/// </summary>
public record EmpresaContratistaListadoDto(
    Guid Id, string? RazonSocial, string? Cif, string? Cnae, string? OrganizacionSpa);

/// <summary>
/// Las Empresas contratistas de quien mira: las que participan en algún contrato de acceso de su Asignación de Cartera y las
/// Empresas contraparte libres (<see cref="AlcanceEmpresasContratistas"/>). Una contraparte libre que solo participa en
/// contratos fuera de su cartera no sale: la lista diría que no tiene contratos. No usa la excepción de lectura A-2 del selector
/// de alta, que no vale para la lista ni la ficha: fuera del papel Inbound, la razón social, el CIF, el CNAE y el SPA se limitan
/// a la lectura de Empresas de quien mira (<see cref="EmpresasContratistasInbound"/>, R1-06). La fila de una Empresa con contrato
/// visible se conserva sin esos datos; una contraparte libre que no puede leer no sale. No ofrece Clientes empresariales ni
/// Subcontratas de Outbound sin contrato de acceso visible. Solo desde el lado de gestión.
/// </summary>
[AreaDelEncargo("ContratosAcceso")]
public record ObtenerListadoEmpresasContratistasQuery : IRequest<IReadOnlyList<EmpresaContratistaListadoDto>>;

public class ObtenerListadoEmpresasContratistasQueryHandler(
    IContratosAccesoQueryContext contratosContext,
    IEmpresasQueryContext empresasContext,
    IAlcanceDatosService alcanceDatos,
    ICurrentUserService currentUserService,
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

        var delTenant = contratosContext.ContratosAcceso.AsNoTracking().Where(c => c.TenantId == tenantId);
        var visibles = await ContratoAccesoAutorizacion.VisiblesAsync(delTenant, alcanceDatos, cancellationToken);
        var enVisibles = await visibles.SelectMany(c => c.Participaciones)
            .Select(p => new { p.EmpresaContratistaId, p.Estado }).ToListAsync(cancellationToken);
        var idsEnVisibles = enVisibles.Select(p => p.EmpresaContratistaId).Distinct().ToList();
        var conContratoVisible = enVisibles.Where(p => p.Estado == EstadoParticipacionContrato.Activa)
            .Select(p => p.EmpresaContratistaId).Distinct().ToList();
        var soloEnContratosAjenos = await delTenant.SelectMany(c => c.Participaciones)
            .Select(p => p.EmpresaContratistaId).Where(id => !idsEnVisibles.Contains(id)).Distinct()
            .ToListAsync(cancellationToken);

        var filas = await AlcanceEmpresasContratistas
            .Elegibles(empresasContext.Empresas.AsNoTracking(), empresasContext.RelacionesEmpresariales, conContratoVisible)
            .Where(e => e.TenantId == tenantId && !soloEnContratosAjenos.Contains(e.Id))
            .Select(e => new EmpresaContratistaListadoDto(e.Id, e.RazonSocial, e.Cif, e.Cnae, e.OrganizacionSpa))
            .ToListAsync(cancellationToken);

        if (await EmpresasContratistasInbound.IdsPresentablesAsync(alcanceDatos, currentUserService, cancellationToken) is { } legibles)
            filas = filas.Where(f => legibles.Contains(f.Id) || conContratoVisible.Contains(f.Id))
                .Select(f => legibles.Contains(f.Id) ? f : new EmpresaContratistaListadoDto(f.Id, null, null, null, null))
                .ToList();

        // Se ordena después de ocultar: el orden no puede dejar ver la razón social que no se entrega.
        return filas.OrderBy(f => f.RazonSocial is null).ThenBy(f => f.RazonSocial, StringComparer.CurrentCultureIgnoreCase)
            .ThenBy(f => f.Id).ToList();
    }
}
