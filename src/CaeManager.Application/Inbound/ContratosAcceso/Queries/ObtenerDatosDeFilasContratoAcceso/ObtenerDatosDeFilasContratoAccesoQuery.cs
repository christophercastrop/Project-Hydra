using CaeManager.Application.Centros;
using CaeManager.Application.Common;
using CaeManager.Application.Empresas;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Tenants.Encargo;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Inbound.ContratosAcceso.Queries.ObtenerDatosDeFilasContratoAcceso;

/// <summary>Datos de presentación de los contratos de acceso visibles, identificados por su Id.</summary>
[AreaDelEncargo("ContratosAcceso")]
public record ObtenerDatosDeFilasContratoAccesoQuery(IReadOnlyList<Guid> ContratoIds)
    : IRequest<IReadOnlyList<DatosFilaContratoAccesoDto>>;

public record DatosFilaContratoAccesoDto(
    Guid ContratoAccesoId, string? EmpresaNombre, string? EmpresaCif, string? CentroNombre, string? ClienteEmpresarialNombre);

public class ObtenerDatosDeFilasContratoAccesoQueryHandler(
    IContratosAccesoQueryContext contratosContext, ICentrosQueryContext centrosContext, IEmpresasQueryContext empresasContext,
    IAlcanceDatosService alcanceDatos, IAutorizacionInbound autorizacionInbound, ITenantActual tenantActual, ICurrentUserService usuario)
    : IRequestHandler<ObtenerDatosDeFilasContratoAccesoQuery, IReadOnlyList<DatosFilaContratoAccesoDto>>
{
    public async Task<IReadOnlyList<DatosFilaContratoAccesoDto>> Handle(
        ObtenerDatosDeFilasContratoAccesoQuery request, CancellationToken cancellationToken)
    {
        if (!await autorizacionInbound.TieneAsync(CapacidadInbound.LeerInbound, cancellationToken))
            return [];

        if (tenantActual.TenantId is not { } tenantId || request.ContratoIds.Count == 0)
            return [];

        var contratos = await ContratoAccesoAutorizacion.VisiblesAsync(
            contratosContext.ContratosAcceso.Where(c => c.TenantId == tenantId && request.ContratoIds.Contains(c.Id)),
            alcanceDatos, cancellationToken);

        var centros = centrosContext.Centros.Where(c => c.TenantId == tenantId);
        var centrosVisibles = await alcanceDatos.ObtenerCentroIdsVisiblesAsync(cancellationToken);
        if (centrosVisibles is not null)
            centros = centros.Where(c => centrosVisibles.Contains(c.Id));

        var empresas = empresasContext.Empresas.Where(e => e.TenantId == tenantId && !e.EstaEliminado);
        // El selector exige las dos Empresas del Centro de Trabajo antes de mostrar sus nombres.
        centros = centros.Where(c => empresas.Any(e => e.Id == c.ClienteId)
            && empresas.Any(e => e.Id == c.EmpresaId));

        var empresasContratistas = empresas;
        // Con papel Inbound basta el contrato visible (Q25). En el Tenant de origen rige el ámbito de lectura de Empresas.
        if (await usuario.ObtenerPapelActivoAsync() != PapelActivo.Inbound
            && await alcanceDatos.ObtenerEmpresaIdsVisiblesAsync(cancellationToken) is { } empresasVisibles)
            empresasContratistas = empresasContratistas.Where(e => empresasVisibles.Contains(e.Id));

        return await (
            from contrato in contratos
            join empresa in empresasContratistas on contrato.EmpresaContratistaId equals empresa.Id into empresasDelContrato
            from empresa in empresasDelContrato.DefaultIfEmpty()
            join centro in centros on contrato.CentroId equals centro.Id into centrosDelContrato
            from centro in centrosDelContrato.DefaultIfEmpty()
            join clienteEmpresarial in empresas on contrato.ClienteEmpresarialId equals clienteEmpresarial.Id into clientesDelContrato
            from clienteEmpresarial in clientesDelContrato.DefaultIfEmpty()
            select new DatosFilaContratoAccesoDto(
                contrato.Id, empresa == null ? null : empresa.RazonSocial, empresa == null ? null : empresa.Cif,
                centro == null ? null : centro.Nombre,
                centro == null || clienteEmpresarial == null ? null : clienteEmpresarial.RazonSocial))
            .ToListAsync(cancellationToken);
    }
}
