using CaeManager.Application.Common;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.ContratosAcceso.AptosHoy;
using CaeManager.Application.Inbound.ContratosAcceso.LecturaInbound;
using CaeManager.Application.Inbound.Requisitos;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Application.TiposDocumento;
using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.ContratosAcceso;
using CaeManager.Domain.Inbound.Requisitos;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Inbound.ContratosAcceso.Queries.ObtenerColaValidacionInbound;

/// <summary>
/// El criterio de aceptación que el Tenant TCE escribió en los requisitos que cubre un tipo de documento, para un sujeto de un
/// contrato de acceso. Se lee al abrir el documento, no con la cola. Solo lee configuración del Tenant TCE: no toca el original
/// ni deja traza en el Tenant de la Empresa contratista.
/// Muestra lo mismo que exige la aptitud del Tenant TCE, que no conoce la modalidad de contratación del Trabajador y por eso
/// no aplica su máscara (ver <c>ILectorRequerimientosTec</c>, «Dónde no hay paridad»).
/// </summary>
/// <param name="TrabajadorId">Null en un Documento de la Empresa contratista.</param>
[AreaDelEncargo("ContratosAcceso")]
public record ObtenerCriterioAceptacionInboundQuery(Guid ContratoAccesoId, Guid TipoDocumentoId, Guid? TrabajadorId)
    : IRequest<CriterioAceptacionInboundDto?>;

/// <param name="Texto">Null si ningún requisito que cubre ese tipo tiene criterio escrito.</param>
public sealed record CriterioAceptacionInboundDto(string? Texto);

/// <summary>
/// Misma autoridad que la cola: <see cref="CapacidadInbound.ValidarInbound"/> y contrato legible. Sin ella, o si hoy nada pide
/// ese tipo a ese sujeto, devuelve null. Como la cola, descarta la cartera memoizada y vuelve a comprobar la autoridad al acabar.
/// </summary>
public class ObtenerCriterioAceptacionInboundQueryHandler(
    IContratosAccesoQueryContext contratosContext,
    IAlcanceDatosService alcanceDatos,
    ICurrentUserService currentUser,
    IPlantillasRequisitosQueryContext plantillasContext,
    ITiposDocumentoQueryContext tiposContext,
    IAutorizacionInbound autorizacionInbound,
    IInvalidadorAlcance? invalidador = null)
    : IRequestHandler<ObtenerCriterioAceptacionInboundQuery, CriterioAceptacionInboundDto?>
{
    public async Task<CriterioAceptacionInboundDto?> Handle(
        ObtenerCriterioAceptacionInboundQuery request, CancellationToken cancellationToken)
    {
        var cartera = invalidador ?? alcanceDatos as IInvalidadorAlcance;
        cartera?.Invalidar();
        if (!await autorizacionInbound.TieneAsync(CapacidadInbound.ValidarInbound, cancellationToken)
            || await currentUser.ObtenerUsuarioActualIdAsync() is not { } usuario || usuario == Guid.Empty)
            return null;

        async Task<ContratoAcceso?> LegibleAsync() => await (await LecturaInboundAutoridad.LegiblesAsync(
                contratosContext.ContratosAcceso.Where(c => c.Id == request.ContratoAccesoId && c.TenantContratistaId != null),
                alcanceDatos, currentUser, cancellationToken))
            .AsNoTracking().FirstOrDefaultAsync(cancellationToken);
        if (await LegibleAsync() is not { } contrato)
            return null;

        var hoy = DiaDeNegocio.Hoy();
        var exigencias = (await ValoradorRequisitoInbound.PrepararExigenciasAsync(contratosContext, plantillasContext, tiposContext,
            null, [contrato], hoy, false, cancellationToken, soloDefinicion: true))(hoy);
        var entidad = request.TrabajadorId is null ? EntidadRequisito.Empresa : EntidadRequisito.Trabajador;
        var niveles = exigencias.Pedidos(contrato.Id, contrato.PaisEmpresaContratista, entidad, request.TrabajadorId)
            .SelectMany(r => r.Niveles).Where(n => n.TiposQueLoCubren.Contains(request.TipoDocumentoId)).ToList();
        if (niveles.Count == 0)
            return null;

        cartera?.Invalidar();
        if (await currentUser.ObtenerUsuarioActualIdAsync() != usuario
            || !await autorizacionInbound.TieneAsync(CapacidadInbound.ValidarInbound, cancellationToken)
            || (await LegibleAsync())?.Version != contrato.Version)
            return null;

        // El mismo separador con el que el Tenant TEC ve los criterios de su requerimiento.
        var criterios = niveles.Select(n => n.Criterio).Where(c => !string.IsNullOrWhiteSpace(c)).Distinct(StringComparer.Ordinal).ToList();
        return new(criterios.Count == 0 ? null : string.Join(" · ", criterios));
    }
}
