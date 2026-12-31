using CaeManager.Application.Inbound.ContratosAcceso.EvidenciasInbound;
using CaeManager.Application.Inbound.Requisitos;
using CaeManager.Application.TiposDocumento;
using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.PendientesValidacion;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Inbound.ContratosAcceso.PendientesValidacion;

public readonly record struct SubidaParaIndiceInbound(
    Guid DocumentoId, Guid? TrabajadorId, string TipoDocumentoNombre, DateTime SubidoUtc);

/// <summary>Concilia un contrato completo del Tenant del Cliente empresarial, sin aplicar veredictos.</summary>
public sealed class ConciliadorIndiceInbound(
    IContratosAccesoQueryContext contratos, IEvidenciasInboundQueryContext evidencias,
    IPlantillasRequisitosQueryContext plantillas, ITiposDocumentoQueryContext tipos)
{
    public async Task<List<PendienteValidacionInbound>> ConciliarAsync(
        Guid contratoId, IReadOnlyList<SubidaParaIndiceInbound> subidas,
        IReadOnlyList<PendienteValidacionInbound> pendientes, DateTime ahoraUtc, CancellationToken ct)
    {
        // Una decisión en ventana no genera evidencia. La evidencia firme, incluso rechazada,
        // cierra solo su original. Una renovación del mismo tipo tiene otro DocumentoId.
        var registros = await evidencias.EvidenciasInbound.Where(e => e.ContratoAccesoId == contratoId)
            .Select(e => new { e.DocumentoOrigenId, e.SubidoEnUtc }).ToListAsync(ct);
        var resueltos = registros.Select(e => e.DocumentoOrigenId).ToHashSet();
        var porIndexar = new Dictionary<Guid, (SubidaParaIndiceInbound Subida, Guid? Tipo)>();
        if (subidas.Count > 0)
        {
            var hoy = DiaDeNegocio.De(ahoraUtc);
            var participaciones = await contratos.ContratosAcceso.AsNoTracking().Where(c => c.Id == contratoId)
                .SelectMany(c => c.Participaciones.Where(p => p.TenantContratistaId == c.TenantContratistaId))
                .ToListAsync(ct);
            var vigentes = participaciones.Where(p => p.VigenteEn(hoy)).ToList();
            var catalogo = await CatalogoValidacionInbound.LeerAsync(tipos, ct);
            var sinFecha = registros.Where(e => e.SubidoEnUtc == null).Select(e => e.DocumentoOrigenId).ToHashSet();
            foreach (var subida in subidas)
            {
                if (vigentes.Count > 0 && !vigentes.Any(p => p.AdmiteSubida(subida.SubidoUtc)))
                    continue;
                if (resueltos.Contains(subida.DocumentoId))
                {
                    // Igual que el registro de evidencias, un reingreso con corte puede recuperar
                    // un original con una única evidencia antigua sin fecha de subida.
                    if (!sinFecha.Contains(subida.DocumentoId) || vigentes is not [{ CorteRequisitosEnUtc: not null }])
                        continue;
                    var anterior = await RegistroDelOriginal.LeerAsync(contratos, evidencias, plantillas, tipos,
                        contratoId, subida.DocumentoId, ct);
                    if (anterior.ImpideRegistro(subida.SubidoUtc))
                        continue;
                    resueltos.Remove(subida.DocumentoId);
                }

                var tipo = catalogo.Resolver(subida.TrabajadorId, subida.TipoDocumentoNombre);
                if (tipo is { RevelaSalud: true } or { SoloConclusionAptitud: true })
                    continue;
                porIndexar.Add(subida.DocumentoId, (subida, tipo?.Id));
            }
        }

        foreach (var entrada in pendientes)
        {
            if (resueltos.Contains(entrada.DocumentoOrigenId))
                entrada.ResolverConVeredicto(ahoraUtc);
            else if (!porIndexar.TryGetValue(entrada.DocumentoOrigenId, out var actual)
                || entrada.SubidoEnUtc != actual.Subida.SubidoUtc || entrada.TrabajadorOrigenId != actual.Subida.TrabajadorId)
            {
                // La procedencia es inmutable. Si el original sigue legible, queda por indexar
                // con el sujeto y la fecha autorizados, incluso si la entrada histórica no tenía fecha.
                entrada.Retirar(ahoraUtc);
            }
            else
            {
                porIndexar.Remove(entrada.DocumentoOrigenId);
                if (entrada.TipoDocumentoId != actual.Tipo)
                    entrada.CorresponderTipo(actual.Tipo);
            }
        }

        return porIndexar.Values.Select(f => PendienteValidacionInbound.Indexar(
            new(contratoId, f.Subida.DocumentoId), f.Subida.TrabajadorId, f.Tipo, ahoraUtc, f.Subida.SubidoUtc)).ToList();
    }
}
