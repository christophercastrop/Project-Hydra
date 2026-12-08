using CaeManager.Application.Centros;
using CaeManager.Application.Common;
using CaeManager.Application.Empresas;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Tenants.Encargo;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Inbound.ContratosAcceso.Queries.CentrosInbound;

public sealed record CentroParaAltaContratoAccesoDto(Guid Id, string Nombre, Guid ClienteEmpresarialId, string TitularRazonSocial);

public sealed record CentroInboundDetalleDto(Guid Id, string Nombre, string? Direccion, string TitularRazonSocial);

[AreaDelEncargo("ContratosAcceso")]
public sealed record ObtenerCentrosParaAltaContratoAccesoQuery : IRequest<IReadOnlyList<CentroParaAltaContratoAccesoDto>>;

[AreaDelEncargo("ContratosAcceso")]
public sealed record ObtenerCentroInboundPorIdQuery(Guid Id) : IRequest<CentroInboundDetalleDto?>;

public sealed class ObtenerCentrosParaAltaContratoAccesoQueryHandler(
    ICentrosQueryContext centrosContext, IEmpresasQueryContext empresasContext, IAlcanceDatosService alcanceDatos,
    IAutorizacionInbound autorizacionInbound, ITenantActual tenantActual)
    : IRequestHandler<ObtenerCentrosParaAltaContratoAccesoQuery, IReadOnlyList<CentroParaAltaContratoAccesoDto>>
{
    public async Task<IReadOnlyList<CentroParaAltaContratoAccesoDto>> Handle(
        ObtenerCentrosParaAltaContratoAccesoQuery request, CancellationToken cancellationToken)
    {
        if (!await autorizacionInbound.TieneAsync(CapacidadInbound.GestionarInbound, cancellationToken)
            || tenantActual.TenantId is not { } tenantId)
            return [];

        var idsVisibles = await alcanceDatos.CentrosVisiblesAsync(cancellationToken);
        var centros = centrosContext.Centros;
        if (idsVisibles is not null)
            centros = centros.Where(centro => idsVisibles.Contains(centro.Id));

        return await (
            from centro in centros
            join titular in empresasContext.Empresas
                on new { centro.TenantId, Id = centro.ClienteId } equals new { titular.TenantId, titular.Id }
            where centro.TenantId == tenantId && !centro.EstaEliminado && !titular.EstaEliminado
            orderby titular.RazonSocial, centro.Nombre
            select new CentroParaAltaContratoAccesoDto(centro.Id, centro.Nombre, titular.Id, titular.RazonSocial))
            .ToListAsync(cancellationToken);
    }
}

public sealed class ObtenerCentroInboundPorIdQueryHandler(
    ICentrosQueryContext centrosContext, IEmpresasQueryContext empresasContext, IAlcanceDatosService alcanceDatos,
    IAutorizacionInbound autorizacionInbound, ITenantActual tenantActual)
    : IRequestHandler<ObtenerCentroInboundPorIdQuery, CentroInboundDetalleDto?>
{
    public async Task<CentroInboundDetalleDto?> Handle(ObtenerCentroInboundPorIdQuery request, CancellationToken cancellationToken)
    {
        if (!await autorizacionInbound.TieneAsync(CapacidadInbound.LeerInbound, cancellationToken)
            || tenantActual.TenantId is not { } tenantId
            || !await alcanceDatos.CentroVisibleAsync(request.Id, cancellationToken))
            return null;

        return await (
            from centro in centrosContext.Centros
            join titular in empresasContext.Empresas
                on new { centro.TenantId, Id = centro.ClienteId } equals new { titular.TenantId, titular.Id }
            where centro.Id == request.Id && centro.TenantId == tenantId && !centro.EstaEliminado && !titular.EstaEliminado
            select new CentroInboundDetalleDto(centro.Id, centro.Nombre, centro.Direccion, titular.RazonSocial))
            .FirstOrDefaultAsync(cancellationToken);
    }
}
