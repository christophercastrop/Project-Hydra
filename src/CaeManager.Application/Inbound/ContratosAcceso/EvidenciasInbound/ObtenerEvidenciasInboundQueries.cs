using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Common;
using CaeManager.Application.Inbound.ContratosAcceso.LecturaInbound;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Application.TiposDocumento;
using CaeManager.Domain.Inbound.EvidenciasInbound;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Inbound.ContratosAcceso.EvidenciasInbound;

// Lecturas de las evidencias del Tenant del Cliente empresarial: no tocan el otro Tenant (son copias propias) y siguen
// después de una revocación, de una retirada o de un rechazo de la asignación (EvidenciasInboundProyeccion). La autoridad es la de LecturaInboundAutoridad sobre el contrato; null = no encontrado, sin
// distinguir contrato invisible, rol que no valida o evidencia inexistente. La referencia del archivo copiado no sale.

[AreaDelEncargo("ContratosAcceso")]
public record ObtenerEvidenciasInboundQuery(Guid ContratoAccesoId) : IRequest<IReadOnlyList<EvidenciaInboundDto>?>;

[AreaDelEncargo("ContratosAcceso")]
public record ObtenerEvidenciaInboundPorIdQuery(Guid EvidenciaId) : IRequest<EvidenciaInboundDto?>;

public class ObtenerEvidenciasInboundQueryHandler(
    IEvidenciasInboundQueryContext evidenciasContext, ITiposDocumentoQueryContext tiposContext,
    IContratosAccesoQueryContext contratosContext, IAlcanceDatosService alcanceDatos, ICurrentUserService currentUser, IAutorizacionInbound autorizacionInbound)
    : IRequestHandler<ObtenerEvidenciasInboundQuery, IReadOnlyList<EvidenciaInboundDto>?>
{
    public async Task<IReadOnlyList<EvidenciaInboundDto>?> Handle(ObtenerEvidenciasInboundQuery request, CancellationToken cancellationToken)
    {
        if (!await autorizacionInbound.TieneAsync(CapacidadInbound.LeerInbound, cancellationToken))
            return null;

        if (!await LecturaInboundAutoridad.PuedeLeerAsync(request.ContratoAccesoId, contratosContext, alcanceDatos, currentUser, cancellationToken))
            return null;

        // Sin seguimiento: la Version del DTO es la que comprueba el cambio de veredicto (E07), y una entidad ya
        // rastreada por un contexto de vida larga la devolvería obsoleta.
        var evidencias = await evidenciasContext.EvidenciasInbound.AsNoTracking()
            .Where(e => e.ContratoAccesoId == request.ContratoAccesoId)
            .OrderByDescending(e => e.ValidadaEnUtc).ThenBy(e => e.Id)
            .ToListAsync(cancellationToken);
        return await EvidenciasInboundProyeccion.ADtosAsync(evidencias, tiposContext, cancellationToken);
    }
}

public class ObtenerEvidenciaInboundPorIdQueryHandler(
    IEvidenciasInboundQueryContext evidenciasContext, ITiposDocumentoQueryContext tiposContext,
    IContratosAccesoQueryContext contratosContext, IAlcanceDatosService alcanceDatos, ICurrentUserService currentUser, IAutorizacionInbound autorizacionInbound)
    : IRequestHandler<ObtenerEvidenciaInboundPorIdQuery, EvidenciaInboundDto?>
{
    public async Task<EvidenciaInboundDto?> Handle(ObtenerEvidenciaInboundPorIdQuery request, CancellationToken cancellationToken)
    {
        if (!await autorizacionInbound.TieneAsync(CapacidadInbound.LeerInbound, cancellationToken))
            return null;

        var evidencia = await evidenciasContext.EvidenciasInbound.AsNoTracking().FirstOrDefaultAsync(e => e.Id == request.EvidenciaId, cancellationToken);
        if (evidencia is null
            || !await LecturaInboundAutoridad.PuedeLeerAsync(evidencia.ContratoAccesoId, contratosContext, alcanceDatos, currentUser, cancellationToken))
            return null;

        return (await EvidenciasInboundProyeccion.ADtosAsync([evidencia], tiposContext, cancellationToken)).Single();
    }
}

/// <summary>
/// La proyección de las copias de evidencia a su DTO.
/// <para>
/// <b>Conservación del DNI (normativo).</b> La copia conserva el nombre y el documento de identidad completo del
/// Trabajador (<c>SujetoDocumentoIdentidad</c>) y se proyecta sin enmascarar, también cuando la asignación del Trabajador
/// al contrato se retira o se rechaza después de validar. Es la conservación decidida para la revocación del
/// consentimiento (Q-4 (a), P-5, DN-4 (b), R-13), extendida a la retirada y al rechazo de la asignación por decisión de
/// Chris del 2026-12-10 (R3-01). No se enmascara nada aquí. El plazo de retención de estas copias sigue pendiente de
/// DI-11.
/// </para>
/// </summary>
internal static class EvidenciasInboundProyeccion
{
    /// <summary>
    /// ¿La evidencia está Aceptada (y no Rechazada)? Quien solo necesita saberlo (p. ej. «Aptos hoy») lo pregunta aquí y no
    /// nombra <c>EstadoAcreditacion</c>, que es del Núcleo compartido con Outbound (K-5, lista cerrada Inbound a Outbound).
    /// </summary>
    public static bool EstaAceptada(EvidenciaInbound evidencia) =>
        evidencia.Estado == Domain.Documentos.EstadoAcreditacion.Aceptada;

    /// <summary>¿La evidencia está Rechazada? (la comprobación de credencial, AF-05b, distingue «rechazado» de «sin documento»).</summary>
    public static bool EstaRechazada(EvidenciaInbound evidencia) =>
        evidencia.Estado == Domain.Documentos.EstadoAcreditacion.Rechazada;

    /// <summary>La misma pregunta que <see cref="EstaAceptada"/>, como expresión traducible a SQL para filtrar en consulta.</summary>
    public static System.Linq.Expressions.Expression<Func<EvidenciaInbound, bool>> AceptadaEnConsulta { get; } =
        e => e.Estado == Domain.Documentos.EstadoAcreditacion.Aceptada;

    public static async Task<IReadOnlyList<EvidenciaInboundDto>> ADtosAsync(
        IReadOnlyList<EvidenciaInbound> evidencias, ITiposDocumentoQueryContext tiposContext, CancellationToken cancellationToken)
    {
        var tipoIds = evidencias.Select(e => e.TipoDocumentoId).Distinct().ToList();
        var nombres = await tiposContext.TiposDocumento
            .Where(t => tipoIds.Contains(t.Id))
            .ToDictionaryAsync(t => t.Id, t => t.Nombre, cancellationToken);

        return evidencias.Select(e => new EvidenciaInboundDto(
                e.Id, e.ContratoAccesoId, e.TenantOrigenId, e.DocumentoOrigenId, e.AutorizacionId, e.TipoDocumentoId,
                nombres.GetValueOrDefault(e.TipoDocumentoId, string.Empty), e.TrabajadorOrigenId, e.SujetoNombre,
                e.SujetoDocumentoIdentidad, e.FechaEmision, e.FechaVencimiento, e.SoloConclusionAptitud, e.ConclusionAptitud,
                e.ArchivoUrl is not null, e.HuellaSha256, e.Estado, e.CausaRechazo, e.MotivoRechazo, e.ValidadaPorUsuarioId,
                e.ValidadaEnUtc, e.Version))
            .ToList();
    }
}
