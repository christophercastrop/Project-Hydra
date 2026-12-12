using CaeManager.Application.Centros;
using CaeManager.Application.Common;
using CaeManager.Application.Empresas;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Tenants.Encargo;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Inbound.ContratosAcceso.Queries.CentrosInbound;

/// <summary>Un Centro elegible en el alta de un contrato de acceso, con el Cliente empresarial al que pertenece.</summary>
public sealed record CentroParaAltaContratoAccesoDto(
    Guid Id, string Nombre, Guid ClienteEmpresarialId, string ClienteEmpresarialRazonSocial);

/// <summary>La cabecera de la ficha de Centro de Inbound (tarjeta 14).</summary>
public sealed record CentroInboundDetalleDto(Guid Id, string Nombre, string? Direccion, string ClienteEmpresarialRazonSocial);

/// <summary>
/// Los Centros entre los que se elige al dar de alta un contrato de acceso. Es una consulta de Inbound, y no
/// <c>ObtenerCentrosParaSelectorQuery</c> del Núcleo, para que corra dentro de <see cref="AmbitoPeticionInbound"/>: con papel
/// Inbound, el alcance de datos solo se abre dentro de una petición de Inbound, y fuera de ella el selector salía vacío.
/// También sin papel Inbound, el alta y la ficha excluyen los Centros cuyo Cliente empresarial tiene
/// <c>EsCritico</c> nulo cuando la Asignación de Cartera cubre el Tenant propietario entero.
/// Esa cartera solo incluye Empresas con <c>EsCritico</c> informado y el comando de alta ya rechazaba esos Centros.
/// </summary>
[AreaDelEncargo("ContratosAcceso")]
public sealed record ObtenerCentrosParaAltaContratoAccesoQuery : IRequest<IReadOnlyList<CentroParaAltaContratoAccesoDto>>;

/// <summary>
/// La cabecera de la ficha de Centro de Inbound. Consulta de Inbound por el mismo motivo que
/// <see cref="ObtenerCentrosParaAltaContratoAccesoQuery"/>; <c>null</c> si el Centro no existe, está de baja o no es visible.
/// Comparte la exclusión por cartera del alta también sin papel Inbound.
/// </summary>
[AreaDelEncargo("ContratosAcceso")]
public sealed record ObtenerCentroInboundPorIdQuery(Guid Id) : IRequest<CentroInboundDetalleDto?>;

/// <summary>
/// Pide la misma capacidad que dar de alta el contrato de acceso (<see cref="CapacidadInbound.GestionarInbound"/>), como el
/// selector de Empresas contratistas. Acota a los Centros sin baja del Tenant actual dentro del ámbito efectivo de Centros y,
/// además, a los de un Cliente empresarial de la cartera con la que decide el alta
/// (<see cref="ContratoAccesoAutorizacion.CarteraDeClientesEmpresarialesAsync"/>): un Centro que el alta rechazaría no se
/// ofrece. El Tenant lo deciden el filtro global de EF y la RLS, y además se comprueba aquí contra <see cref="ITenantActual"/>
/// en Centros y en Empresas: sin Tenant resuelto, la lista sale vacía. Como el selector del Núcleo, excluye además
/// el Centro si la Empresa de <c>Centro.EmpresaId</c> está de baja. El comando de alta no comprueba esa Empresa.
/// </summary>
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

        var empresas = empresasContext.Empresas.Where(e => e.TenantId == tenantId && !e.EstaEliminado);
        var centros = centrosContext.Centros.Where(c => c.TenantId == tenantId && !c.EstaEliminado)
            .Where(c => empresas.Any(e => e.Id == c.EmpresaId));
        var idsVisibles = await alcanceDatos.CentrosVisiblesAsync(cancellationToken);
        if (idsVisibles is not null)
            centros = centros.Where(centro => idsVisibles.Contains(centro.Id));

        var clientes = empresas;
        var cartera = await ContratoAccesoAutorizacion.CarteraDeClientesEmpresarialesAsync(alcanceDatos, cancellationToken);
        if (cartera is not null)
            clientes = clientes.Where(empresa => cartera.Contains(empresa.Id));

        var pares = await centros.ConSuClienteEmpresarial(clientes, ordenarPorClienteEmpresarialYCentro: true)
            .ToListAsync(cancellationToken);
        return pares
            .Select(par => new CentroParaAltaContratoAccesoDto(
                par.CentroId, par.NombreCentro, par.ClienteEmpresarialId, par.RazonSocialClienteEmpresarial))
            .ToList();
    }
}

/// <summary>
/// Pide <see cref="CapacidadInbound.LeerInbound"/>, como el resto de lecturas de la ficha (contratos de acceso y Aptos hoy).
/// El Centro y sus dos Empresas deben estar activos en el Tenant propietario. Como en el selector, se comprueba
/// la visibilidad del Centro y la del Cliente empresarial. La baja de la Empresa de <c>Centro.EmpresaId</c>
/// impide mostrar la ficha, igual que en el selector, aunque el comando de alta no comprueba esa Empresa.
/// En otro caso devuelve <c>null</c>, sin distinguir «no existe» de «no lo ves».
/// </summary>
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

        var empresas = empresasContext.Empresas.Where(e => e.TenantId == tenantId && !e.EstaEliminado);
        var centro = centrosContext.Centros.Where(c => c.TenantId == tenantId && !c.EstaEliminado && c.Id == request.Id)
            .Where(c => empresas.Any(e => e.Id == c.EmpresaId));
        var par = await centro.ConSuClienteEmpresarial(empresas).FirstOrDefaultAsync(cancellationToken);
        if (par is null || !await ContratoAccesoAutorizacion.VisibleAsync(par.ClienteEmpresarialId, alcanceDatos, cancellationToken))
            return null;

        var direccion = await centro.Select(c => c.Direccion).FirstOrDefaultAsync(cancellationToken);
        return new CentroInboundDetalleDto(par.CentroId, par.NombreCentro, direccion, par.RazonSocialClienteEmpresarial);
    }
}
