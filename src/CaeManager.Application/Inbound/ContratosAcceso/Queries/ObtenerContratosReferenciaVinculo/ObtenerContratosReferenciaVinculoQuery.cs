using CaeManager.Application.Common;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.ContratosAcceso.Commands.VincularTenantContratista;
using CaeManager.Application.Tenants.Encargo;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Inbound.ContratosAcceso.Queries.ObtenerContratosReferenciaVinculo;

/// <summary>
/// El contrato que usaría el atajo «vincular como en otro contrato» (DN-1 (a)) para un contrato aún sin vincular: el más
/// reciente de los vinculados y no finalizados con la misma Empresa contratista en la cartera de quien pregunta
/// (<see cref="ReferenciaVinculo"/>, la misma regla que <see cref="VincularComoEnContratoCommand"/>; DECISION_LOG 2026-12-06,
/// «Solo vigentes»). Null si no hay, si el contrato no existe, está fuera de cartera o ya está vinculado: sin referencia, la
/// pantalla no ofrece el atajo. Nunca lleva el Tenant TEC.
/// </summary>
[AreaDelEncargo("ContratosAcceso")]
public record ObtenerContratosReferenciaVinculoQuery(Guid ContratoAccesoId) : IRequest<ContratoReferenciaVinculoDto?>;

/// <summary>El contrato de referencia del atajo, con lo justo para reconocerlo.</summary>
public record ContratoReferenciaVinculoDto(Guid Id, Guid CentroId, DateOnly FechaInicio, DateOnly? FechaFin);

/// <summary>
/// La autoridad del atajo: <see cref="CapacidadInbound.GestionarInbound"/>, lado de gestión y la cartera del Cliente
/// empresarial de cada contrato (<see cref="ContratoAccesoAutorizacion"/>).
/// </summary>
public class ObtenerContratosReferenciaVinculoQueryHandler(
    IContratosAccesoQueryContext contratosContext, IAlcanceDatosService alcanceDatos, IAutorizacionInbound autorizacionInbound)
    : IRequestHandler<ObtenerContratosReferenciaVinculoQuery, ContratoReferenciaVinculoDto?>
{
    public async Task<ContratoReferenciaVinculoDto?> Handle(ObtenerContratosReferenciaVinculoQuery request, CancellationToken cancellationToken)
    {
        if (!await autorizacionInbound.TieneAsync(CapacidadInbound.GestionarInbound, cancellationToken))
            return null;
        if (!await alcanceDatos.OperaDesdeElLadoDeGestionAsync(cancellationToken))
            return null;

        var visibles = await ContratoAccesoAutorizacion.VisiblesAsync(contratosContext.ContratosAcceso, alcanceDatos, cancellationToken);
        var contrato = await visibles
            .Where(c => c.Id == request.ContratoAccesoId && c.TenantContratistaId == null)
            .Select(c => new { c.Id, c.EmpresaContratistaId })
            .FirstOrDefaultAsync(cancellationToken);
        if (contrato is null)
            return null;

        var referencia = await ReferenciaVinculo.MasRecienteAsync(
            contratosContext.ContratosAcceso.AsNoTracking(), contrato.Id, contrato.EmpresaContratistaId, alcanceDatos, cancellationToken);
        return referencia is null ? null : new ContratoReferenciaVinculoDto(referencia.Id, referencia.CentroId, referencia.FechaInicio, referencia.FechaFin);
    }
}
