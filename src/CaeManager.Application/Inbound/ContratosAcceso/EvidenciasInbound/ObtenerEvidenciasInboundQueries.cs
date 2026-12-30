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
        var ocultos = await EvidenciasInboundProyeccion.ContratosConEmpresaNoPresentableAsync(
            [request.ContratoAccesoId], contratosContext, alcanceDatos, currentUser, cancellationToken);
        var filas = await EvidenciasInboundProyeccion.ADtosAsync(evidencias, tiposContext, ocultos, cancellationToken);
        if (evidenciasContext.RevisionesVisibles is not { } cola || filas.Count == 0)
            return filas;
        var ids = filas.Select(f => f.Id).ToArray();
        var pendientes = await cola.Where(r => ids.Contains(r.EvidenciaId)).Distinct()
            .ToDictionaryAsync(r => r.EvidenciaId, cancellationToken);
        return filas.Select(f => pendientes.TryGetValue(f.Id, out var revision)
            ? f with { PendientePorIdentidad = true, Version = revision.TestigoDiferido ?? f.Version }
            : f).ToList();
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

        var ocultos = await EvidenciasInboundProyeccion.ContratosConEmpresaNoPresentableAsync(
            [evidencia.ContratoAccesoId], contratosContext, alcanceDatos, currentUser, cancellationToken);
        var fila = (await EvidenciasInboundProyeccion.ADtosAsync([evidencia], tiposContext, ocultos, cancellationToken)).Single();
        var revision = evidenciasContext.RevisionesVisibles is { } cola
            ? await cola.FirstOrDefaultAsync(r => r.EvidenciaId == evidencia.Id, cancellationToken) : null;
        return fila with { PendientePorIdentidad = revision is not null, Version = revision?.TestigoDiferido ?? fila.Version };
    }
}

/// <summary>
/// La proyección de las copias de evidencia a su DTO.
/// <para>
/// <b>Conservación del DNI (normativo).</b> La copia conserva el nombre y el documento de identidad completo del
/// Trabajador (<c>SujetoDocumentoIdentidad</c>) y se proyecta sin enmascarar, también cuando la asignación del Trabajador
/// al contrato se retira o se rechaza después de validar. Es la conservación decidida para la revocación del
/// consentimiento (Q-4 (a), P-5, DN-4 (b), R-13), extendida a la retirada y al rechazo de la asignación por decisión de
/// Chris del 2026-12-10 (R3-01). Nada del Trabajador se enmascara aquí. El plazo de retención de estas copias sigue
/// pendiente de DI-11.
/// </para>
/// <para>
/// <b>Empresa contratista fuera de ámbito (A-2).</b> La copia de una evidencia de Empresa lleva la razón social y el CIF de
/// la Empresa contratista del contrato. Si esa Empresa queda fuera del ámbito de lectura de Empresas de quien lee, la
/// evidencia sale igual, con <c>SujetoNombre</c> y <c>SujetoDocumentoIdentidad</c> a null, como las demás lecturas de A-2.
/// </para>
/// </summary>
internal static class EvidenciasInboundProyeccion
{
    /// <summary>¿La evidencia está Aceptada?</summary>
    public static bool EstaAceptada(IEvidenciaValorable evidencia) =>
        evidencia.Estado == EstadoEvidenciaInbound.Aceptada;

    /// <summary>¿La evidencia está Rechazada? (la comprobación de credencial, AF-05b, distingue «rechazado» de «sin documento»).</summary>
    public static bool EstaRechazada(IEvidenciaValorable evidencia) =>
        evidencia.Estado == EstadoEvidenciaInbound.Rechazada;

    /// <summary>La misma pregunta que <see cref="EstaAceptada"/>, como expresión traducible a SQL para filtrar en consulta.</summary>
    public static System.Linq.Expressions.Expression<Func<EvidenciaInbound, bool>> AceptadaEnConsulta { get; } =
        e => e.Estado == EstadoEvidenciaInbound.Aceptada;

    /// <summary>
    /// Las que muestran a la persona en un contrato: las Aceptadas y los «No apto», también Rechazados. Un «No apto» Rechazado
    /// está en corrección, y cuenta, o la última de su cadena está Aceptada en ese mismo contrato. No dice si acredita nada ni
    /// sirve para emitir un carné, que exige una Aceptada.
    /// </summary>
    public static System.Linq.Expressions.Expression<Func<EvidenciaInbound, bool>> MuestraALaPersonaEnConsulta { get; } =
        e => e.Estado == EstadoEvidenciaInbound.Aceptada || e.SoloConclusionAptitud && e.ConclusionAptitud == ConclusionAptitud.NoApto;

    /// <summary>
    /// A-2 (DECISION_LOG, 2026-12-12), como R1-06: los contratos de la lista cuya Empresa contratista queda fuera del ámbito
    /// de lectura de Empresas de quien lee (<see cref="EmpresasContratistasInbound.IdsPresentablesAsync"/>; con papel Inbound
    /// basta el contrato visible, Q25). Un contrato que no se encuentra cuenta como oculto: falla cerrado.
    /// </summary>
    public static async Task<IReadOnlySet<Guid>> ContratosConEmpresaNoPresentableAsync(
        IReadOnlyCollection<Guid> contratoIds, IContratosAccesoQueryContext contratosContext, IAlcanceDatosService alcanceDatos,
        ICurrentUserService usuario, CancellationToken cancellationToken)
    {
        if (await EmpresasContratistasInbound.IdsPresentablesAsync(alcanceDatos, usuario, cancellationToken) is not { } visibles)
            return new HashSet<Guid>();

        var empresaPorContrato = await contratosContext.ContratosAcceso
            .Where(c => contratoIds.Contains(c.Id))
            .Select(c => new { c.Id, c.EmpresaContratistaId })
            .ToDictionaryAsync(c => c.Id, c => c.EmpresaContratistaId, cancellationToken);
        return contratoIds
            .Where(id => !empresaPorContrato.TryGetValue(id, out var empresaId) || !visibles.Contains(empresaId))
            .ToHashSet();
    }

    public static async Task<IReadOnlyList<EvidenciaInboundDto>> ADtosAsync(
        IReadOnlyList<EvidenciaInbound> evidencias, ITiposDocumentoQueryContext tiposContext,
        IReadOnlySet<Guid> contratosConEmpresaNoPresentable, CancellationToken cancellationToken)
    {
        var tipoIds = evidencias.Select(e => e.TipoDocumentoId).Distinct().ToList();
        var nombres = await tiposContext.TiposDocumento
            .Where(t => tipoIds.Contains(t.Id))
            .ToDictionaryAsync(t => t.Id, t => t.Nombre, cancellationToken);

        return evidencias.Select(e =>
            {
                // El sujeto de una evidencia sin Trabajador es la Empresa contratista del contrato: su copia de la razón
                // social y el CIF sigue la regla de A-2. La fila se conserva.
                var oculta = e.TrabajadorOrigenId is null && contratosConEmpresaNoPresentable.Contains(e.ContratoAccesoId);
                return new EvidenciaInboundDto(
                    e.Id, e.ContratoAccesoId, e.TenantOrigenId, e.DocumentoOrigenId, e.AutorizacionId, e.TipoDocumentoId,
                    nombres.GetValueOrDefault(e.TipoDocumentoId, string.Empty), e.TrabajadorOrigenId,
                    oculta ? null : e.SujetoNombre, oculta ? null : e.SujetoDocumentoIdentidad, e.FechaEmision,
                    e.FechaVencimiento, e.SoloConclusionAptitud, e.ConclusionAptitud, e.ArchivoUrl is not null, e.HuellaSha256,
                    e.Estado, e.CausaRechazo, e.MotivoRechazo, e.ValidadaPorUsuarioId, e.ValidadaEnUtc, e.Version)
                {
                    Revision = !oculta && e.CriteriosIncumplidos is { } fallos && e.IdentidadConfirmada is { } confirmada
                        ? new RevisionValidacionInbound(fallos, confirmada) : null
                };
            })
            .ToList();
    }
}
