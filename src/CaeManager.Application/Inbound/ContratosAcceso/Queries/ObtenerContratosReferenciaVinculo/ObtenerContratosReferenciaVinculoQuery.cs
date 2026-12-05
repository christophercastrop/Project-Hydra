using CaeManager.Application.Common;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Tenants.Encargo;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Inbound.ContratosAcceso.Queries.ObtenerContratosReferenciaVinculo;

/// <summary>
/// Los contratos que valen como referencia del atajo «vincular como en el contrato X» (DN-1 (a)) para un contrato aún sin
/// vincular: del mismo Tenant TCE (la RLS), en la cartera de quien pregunta, ya vinculados y con la misma Empresa
/// contratista. Lista vacía si el contrato no existe, está fuera de cartera o ya está vinculado. Nunca lleva el Tenant TEC.
/// </summary>
[AreaDelEncargo("ContratosAcceso")]
public record ObtenerContratosReferenciaVinculoQuery(Guid ContratoAccesoId) : IRequest<IReadOnlyList<ContratoReferenciaVinculoDto>>;

/// <summary>Un contrato de referencia del atajo, con lo justo para reconocerlo.</summary>
public record ContratoReferenciaVinculoDto(Guid Id, Guid CentroId, DateOnly FechaInicio, DateOnly? FechaFin);

/// <summary>
/// La autoridad del atajo (<c>VincularComoEnContratoCommand</c>): <see cref="CapacidadInbound.GestionarInbound"/>, lado de
/// gestión y la cartera del Cliente empresarial de cada contrato (<see cref="ContratoAccesoAutorizacion"/>).
/// </summary>
public class ObtenerContratosReferenciaVinculoQueryHandler(
    IContratosAccesoQueryContext contratosContext, IAlcanceDatosService alcanceDatos, IAutorizacionInbound autorizacionInbound)
    : IRequestHandler<ObtenerContratosReferenciaVinculoQuery, IReadOnlyList<ContratoReferenciaVinculoDto>>
{
    public async Task<IReadOnlyList<ContratoReferenciaVinculoDto>> Handle(
        ObtenerContratosReferenciaVinculoQuery request, CancellationToken cancellationToken)
    {
        if (!await autorizacionInbound.TieneAsync(CapacidadInbound.GestionarInbound, cancellationToken))
            return [];
        if (!await alcanceDatos.OperaDesdeElLadoDeGestionAsync(cancellationToken))
            return [];

        var visibles = await ContratoAccesoAutorizacion.VisiblesAsync(contratosContext.ContratosAcceso, alcanceDatos, cancellationToken);
        var contrato = await visibles
            .Where(c => c.Id == request.ContratoAccesoId && c.TenantContratistaId == null)
            .Select(c => new { c.Id, c.EmpresaContratistaId })
            .FirstOrDefaultAsync(cancellationToken);
        if (contrato is null)
            return [];

        return await visibles
            .Where(c => c.Id != contrato.Id && c.EmpresaContratistaId == contrato.EmpresaContratistaId && c.TenantContratistaId != null)
            .OrderByDescending(c => c.FechaInicio).ThenBy(c => c.Id)
            .Select(c => new ContratoReferenciaVinculoDto(c.Id, c.CentroId, c.FechaInicio, c.FechaFin))
            .ToListAsync(cancellationToken);
    }
}
