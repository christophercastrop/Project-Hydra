using CaeManager.Application.Inbound.ContratosAcceso.EvidenciasInbound;
using CaeManager.Domain.Inbound.ContratosAcceso;
using CaeManager.Domain.Inbound.EvidenciasInbound;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Inbound.ContratosAcceso.LecturaInbound;

/// <summary>
/// La baja de un Centro cierra la recepción de sus contratos de acceso: sus originales no salen en la cola, no se abren y no
/// admiten una decisión nueva. Lo ya decidido sigue su curso: se aplica, se deshace, se cierra y se consulta. Se decide al leer,
/// sin tocar el contrato, así que restaurar el Centro la vuelve a abrir. Va aparte de <see cref="LecturaInboundAutoridad"/>
/// porque aplicar una decisión anterior necesita la misma lectura del original.
/// </summary>
public static class RecepcionDelCentro
{
    /// <summary>De <paramref name="contratos"/>, los de un Centro que no está dado de baja.</summary>
    public static IQueryable<ContratoAcceso> ConCentroVigente(
        this IQueryable<ContratoAcceso> contratos, IContratosAccesoQueryContext contexto)
    {
        var vigentes = contexto.CentrosVigentes;
        return contratos.Where(c => vigentes.Contains(c.CentroId));
    }

    /// <summary>Si el contrato admite originales y decisiones nuevos.</summary>
    public static Task<bool> AbiertaAsync(
        Guid contratoAccesoId, IContratosAccesoQueryContext contexto, CancellationToken cancellationToken) =>
        contexto.ContratosAcceso.Where(c => c.Id == contratoAccesoId).ConCentroVigente(contexto).AnyAsync(cancellationToken);

    /// <summary>
    /// Los originales del contrato con evidencia o con una decisión sin deshacer ni descartar: los que se siguen consultando con
    /// la recepción cerrada.
    /// </summary>
    public static async Task<HashSet<Guid>> DecididosAsync(
        Guid contratoAccesoId, IEvidenciasInboundQueryContext evidencias, IVeredictosInboundQueryContext veredictos,
        CancellationToken cancellationToken) =>
        (await evidencias.EvidenciasInbound.Where(e => e.ContratoAccesoId == contratoAccesoId).Select(e => e.DocumentoOrigenId)
            .Concat(veredictos.VeredictosInbound.Where(v => v.ContratoAccesoId == contratoAccesoId
                && v.Estado == EstadoVeredictoInbound.EnVentana).Select(v => v.DocumentoOrigenId))
            .ToListAsync(cancellationToken)).ToHashSet();
}
