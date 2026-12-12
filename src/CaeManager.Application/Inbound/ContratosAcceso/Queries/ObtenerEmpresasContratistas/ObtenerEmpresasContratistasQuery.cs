using CaeManager.Application.Common;
using CaeManager.Application.Empresas;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Tenants.Encargo;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Inbound.ContratosAcceso.Queries.ObtenerEmpresasContratistas;

/// <summary>
/// A-2 (DECISION_LOG, 2026-12-12, #567). Solo la razón social y el CIF de la Empresa contraparte y el Id para
/// seleccionarla. La opción de alta nunca lleva otros datos de la Empresa, recuentos ni información documental.
/// </summary>
public sealed record EmpresaContratistaOpcionDto(Guid Id, string RazonSocial, string? Cif);

/// <summary>
/// Las Empresas contratistas entre las que se elige al dar de alta un contrato de acceso (B-06): las Empresas contraparte
/// (<c>EsPropia = false</c>) sin baja del Tenant propietario, con la excepción de lectura de A-2 para este selector.
/// No pasa por <c>ObtenerSubcontratasParaSelectorQuery</c>, que es de Outbound (arista cerrada Inbound a Outbound, ADR-013
/// § 4.3): lee la Empresa del Núcleo directamente.
/// </summary>
[AreaDelEncargo("ContratosAcceso")]
public record ObtenerEmpresasContratistasQuery : IRequest<IReadOnlyList<EmpresaContratistaOpcionDto>>;

/// <summary>
/// Pide la misma capacidad que dar de alta el contrato de acceso (<see cref="CapacidadInbound.GestionarInbound"/>): la lista
/// solo sirve para elegir la Empresa contratista de un alta, y sin esa capacidad sale vacía. Con papel Inbound se muestran
/// las Empresas contraparte libres y las que participan en contratos visibles. En el Tenant de origen, una Asignación de
/// Cartera de tipo lista puede ver esos mismos datos además de las Empresas de su cartera (A-2, DECISION_LOG, 2026-12-12).
/// Esta excepción de lectura no autoriza la escritura ni se aplica a la ficha, la búsqueda o las exportaciones.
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

        var contratos = contratosContext.ContratosAcceso;
        var idsDelSelector = await AlcanceEmpresasContratistas.IdsElegiblesAsync(
            alcanceDatos, currentUserService, contratos, cancellationToken);

        // B-06 ya incluye las Empresas contraparte libres. Solo en este selector, A-2 añade las participaciones
        // de contratos visibles en origen. Sin una lista explícita de Clientes empresariales no se añade ninguna.
        if (idsDelSelector is not null && await currentUserService.ObtenerPapelActivoAsync() == PapelActivo.TenantDeOrigen
            && await alcanceDatos.ClientesEmpresarialesVisiblesAsync(cancellationToken) is { Count: > 0 } clientesVisibles)
        {
            var deContratosVisibles = await contratos
                .Where(c => c.TenantId == tenantId && clientesVisibles.Contains(c.ClienteEmpresarialId))
                .SelectMany(c => c.Participaciones).Select(p => p.EmpresaContratistaId).Distinct()
                .ToListAsync(cancellationToken);
            idsDelSelector = [.. idsDelSelector.Union(deContratosVisibles)];
        }

        return await AlcanceEmpresasContratistas
            .Elegibles(empresasContext.Empresas, empresasContext.RelacionesEmpresariales, idsDelSelector)
            .Where(e => e.TenantId == tenantId)
            .OrderBy(e => e.RazonSocial).ThenBy(e => e.Id)
            .Select(e => new EmpresaContratistaOpcionDto(e.Id, e.RazonSocial, e.Cif))
            .ToListAsync(cancellationToken);
    }
}
