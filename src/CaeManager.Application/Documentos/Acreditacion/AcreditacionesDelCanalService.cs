using CaeManager.Application.Centros;
using CaeManager.Domain.Documentos;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Documentos.Acreditacion;

/// <inheritdoc cref="IAcreditacionesDelCanal"/>
public class AcreditacionesDelCanalService(
    IDocumentosQueryContext documentosContext, IAcreditacionDocumentoPlataformaRepository acreditaciones) : IAcreditacionesDelCanal
{
    public async Task<IReadOnlyDictionary<Guid, int>> ContarQueVolverianAPendienteAsync(
        IReadOnlyCollection<Guid> canalIds, CancellationToken cancellationToken)
    {
        var operativos = documentosContext.Documentos.Operativos();
        var totales = await documentosContext.AcreditacionesDocumentoPlataforma
            .Where(a => canalIds.Contains(a.CanalGestionDocumentalId) && a.Estado != EstadoAcreditacion.PendienteDeSubir
                && operativos.Any(d => d.Id == a.DocumentoId))
            .GroupBy(a => a.CanalGestionDocumentalId)
            .Select(g => new { g.Key, Total = g.Count() })
            .ToListAsync(cancellationToken);
        return totales.ToDictionary(x => x.Key, x => x.Total);
    }

    public async Task ReiniciarPorCambioDePlataformaAsync(Guid canalId, CancellationToken cancellationToken)
    {
        foreach (var acreditacion in await acreditaciones.ObtenerVigentesPorCanalActualizadasAsync(canalId, cancellationToken))
            acreditacion.ReiniciarPorCambioDePlataforma();
    }
}
