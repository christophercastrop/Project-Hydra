using CaeManager.Application.Centros;
using CaeManager.Application.Comercial.LineaOutbound;
using CaeManager.Application.Common;
using CaeManager.Application.Empresas;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Tenants.Encargo;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Inbound.CentrosPropios;

/// <summary>Un Centro cuya Empresa titular es la Empresa propia del Tenant.</summary>
public sealed record CentroPropioDto(Guid Id, string Nombre);

/// <param name="PuedeCrear">Si <see cref="CrearCentroPropioCommand"/> admitiría un alta de este actor: la pantalla no ofrece lo que se rechazaría.</param>
public sealed record CentrosPropiosDto(bool PuedeCrear, IReadOnlyList<CentroPropioDto> Centros)
{
    public static readonly CentrosPropiosDto Ninguno = new(false, []);
}

/// <summary>
/// Los Centros propios del Tenant TCE, tengan o no contrato de acceso: sin ellos, un Centro recién creado no se vería en
/// «Mis centros», que se forma con los contratos.
/// </summary>
[AreaDelEncargo("ContratosAcceso")]
public sealed record ObtenerCentrosPropiosQuery : IRequest<CentrosPropiosDto>;

public sealed class ObtenerCentrosPropiosQueryHandler(
    IAutorizacionInbound autorizacionInbound, ICentrosQueryContext centrosContext, IEmpresasQueryContext empresasContext,
    ITenantActual tenantActual, IAlcanceDatosService alcanceDatos, ITenantSoloInbound tenantSoloInbound)
    : IRequestHandler<ObtenerCentrosPropiosQuery, CentrosPropiosDto>
{
    public async Task<CentrosPropiosDto> Handle(ObtenerCentrosPropiosQuery request, CancellationToken cancellationToken)
    {
        if (!await autorizacionInbound.TieneAsync(CapacidadInbound.GestionarInbound, cancellationToken)
            || await EmpresaPropiaTitular.ResolverAsync(empresasContext, tenantActual, alcanceDatos, cancellationToken) is not { } propiaId)
            return CentrosPropiosDto.Ninguno;

        var centros = centrosContext.Centros.Where(c => c.ClienteId == propiaId && !c.EstaEliminado);
        if (await alcanceDatos.CentrosVisiblesAsync(cancellationToken) is { } visibles)
            centros = centros.Where(c => visibles.Contains(c.Id));

        var filas = await centros.OrderBy(c => c.Nombre)
            .Select(c => new CentroPropioDto(c.Id, c.Nombre))
            .ToListAsync(cancellationToken);
        return new CentrosPropiosDto(await tenantSoloInbound.EsSoloInboundAsync(tenantActual.TenantId!.Value, cancellationToken), filas);
    }
}