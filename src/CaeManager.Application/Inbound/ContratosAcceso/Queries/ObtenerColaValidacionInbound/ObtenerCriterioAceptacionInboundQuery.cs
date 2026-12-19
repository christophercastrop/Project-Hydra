using CaeManager.Application.Common;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.ContratosAcceso.AptosHoy;
using CaeManager.Application.Inbound.ContratosAcceso.LecturaInbound;
using CaeManager.Application.Inbound.Requisitos;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Application.TiposDocumento;
using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.Requisitos;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Inbound.ContratosAcceso.Queries.ObtenerColaValidacionInbound;

/// <summary>
/// El criterio de aceptación que el Tenant TCE escribió en los requisitos que cubre un tipo de documento, para un sujeto de un
/// contrato de acceso. Se lee al abrir el documento, no con la cola. Solo lee configuración del Tenant TCE: no toca el original
/// ni deja traza en el Tenant de la Empresa contratista.
/// </summary>
/// <param name="TrabajadorId">Null en un Documento de la Empresa contratista.</param>
[AreaDelEncargo("ContratosAcceso")]
public record ObtenerCriterioAceptacionInboundQuery(Guid ContratoAccesoId, Guid TipoDocumentoId, Guid? TrabajadorId)
    : IRequest<CriterioAceptacionInboundDto?>;

/// <param name="Texto">Null si ningún requisito que cubre ese tipo tiene criterio escrito.</param>
public sealed record CriterioAceptacionInboundDto(string? Texto);

/// <summary>
/// Misma autoridad que la cola: <see cref="CapacidadInbound.ValidarInbound"/> y contrato legible. Sin ella, o si hoy nada pide
/// ese tipo a ese sujeto, devuelve null.
/// </summary>
public class ObtenerCriterioAceptacionInboundQueryHandler(
    IContratosAccesoQueryContext contratosContext,
    IAlcanceDatosService alcanceDatos,
    ICurrentUserService currentUser,
    IPlantillasRequisitosQueryContext plantillasContext,
    ITiposDocumentoQueryContext tiposContext,
    IAutorizacionInbound autorizacionInbound)
    : IRequestHandler<ObtenerCriterioAceptacionInboundQuery, CriterioAceptacionInboundDto?>
{
    public async Task<CriterioAceptacionInboundDto?> Handle(
        ObtenerCriterioAceptacionInboundQuery request, CancellationToken cancellationToken)
    {
        if (!await autorizacionInbound.TieneAsync(CapacidadInbound.ValidarInbound, cancellationToken))
            return null;

        var legibles = await LecturaInboundAutoridad.LegiblesAsync(
            contratosContext.ContratosAcceso.Where(c => c.Id == request.ContratoAccesoId && c.TenantContratistaId != null),
            alcanceDatos, currentUser, cancellationToken);
        if (await legibles.AsNoTracking().FirstOrDefaultAsync(cancellationToken) is not { } contrato)
            return null;

        var hoy = DiaDeNegocio.Hoy();
        var exigencias = (await ValoradorRequisitoInbound.PrepararExigenciasAsync(contratosContext, plantillasContext, tiposContext,
            null, [contrato], hoy, false, cancellationToken, soloDefinicion: true))(hoy);
        var entidad = request.TrabajadorId is null ? EntidadRequisito.Empresa : EntidadRequisito.Trabajador;
        var niveles = exigencias.Pedidos(contrato.Id, contrato.PaisEmpresaContratista, entidad, request.TrabajadorId)
            .SelectMany(r => r.Niveles).Where(n => n.TiposQueLoCubren.Contains(request.TipoDocumentoId)).ToList();
        if (niveles.Count == 0)
            return null;

        // El mismo separador con el que el Tenant TEC ve los criterios de su requerimiento.
        var criterios = niveles.Select(n => n.Criterio).Where(c => !string.IsNullOrWhiteSpace(c)).Distinct(StringComparer.Ordinal).ToList();
        return new(criterios.Count == 0 ? null : string.Join(" · ", criterios));
    }
}
