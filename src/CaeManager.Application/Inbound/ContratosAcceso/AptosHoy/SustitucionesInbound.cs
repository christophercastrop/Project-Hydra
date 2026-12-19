using CaeManager.Application.Documentos;
using CaeManager.Application.Inbound.AutorizacionesLectura;
using CaeManager.Application.Inbound.ContratosAcceso.EvidenciasInbound;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Inbound.EvidenciasInbound;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Inbound.ContratosAcceso.AptosHoy;

// Una sola cadena por contrato, origen, sujeto y tipo adjudicado. El Tenant TEC recibe el mismo
// enlace de evidencia expresado en ids de sus documentos. Un rechazo se atraviesa, nunca releva.
internal sealed class SustitucionesInbound
{
    // El historial incluye originales sustituidos. La renuncia interna no cambia la acreditación.
    public static IQueryable<Documento> Versiones(IDocumentosQueryContext documentos) =>
        documentos.Documentos.AsNoTracking().Where(d => !d.EstaEliminado && d.AnonimizadoEnUtc == null);

    private readonly Dictionary<Guid, Guid?> _anteriores;
    private readonly HashSet<Guid> _relevadas = [];
    private readonly HashSet<Guid> _aceptadas = [];

    private SustitucionesInbound(IEnumerable<(Guid Id, Guid? Anterior, bool Aceptada)> versiones)
    {
        _anteriores = [];
        foreach (var (id, anterior, aceptada) in versiones)
        {
            _anteriores.Add(id, anterior);
            if (aceptada)
                _aceptadas.Add(id);
        }
        foreach (var id in _aceptadas)
            Recorrer(id, _relevadas);
        _aceptadas.ExceptWith(_relevadas);
    }

    private void Recorrer(Guid id, HashSet<Guid> visitadas)
    {
        while (_anteriores.GetValueOrDefault(id) is { } previa && visitadas.Add(previa))
            id = previa;
    }

    public bool Cuenta(Guid id) => _aceptadas.Contains(id);

    /// <summary>Si <paramref name="anterior"/> está en la cadena de evidencias que <paramref name="id"/> sustituye.</summary>
    public bool Sustituye(Guid id, Guid anterior)
    {
        var anteriores = new HashSet<Guid>();
        Recorrer(id, anteriores);
        return anteriores.Contains(anterior);
    }

    public bool SustituyeAceptacion(Guid id)
    {
        var anteriores = new HashSet<Guid>();
        Recorrer(id, anteriores);
        return anteriores.Overlaps(_aceptadas);
    }

    public static SustitucionesInbound DelRequerimiento(IEnumerable<VeredictoConEnlaceTec> veredictos) =>
        new(veredictos.Select(v => (v.Veredicto.DocumentoOrigenId, v.DocumentoAnteriorId,
            v.Veredicto is { Estado: EstadoVeredictoTec.Aceptada, FechaEmision: not null })));

    public static void RetirarAnteriores(List<EvidenciaInbound> evidencias)
    {
        if (!evidencias.Any(e => e.EvidenciaAnteriorId.HasValue))
            return;
        var anteriores = new HashSet<Guid>();
        foreach (var grupo in evidencias.Where(e => !e.SoloConclusionAptitud)
                     .GroupBy(e => (e.TenantId, e.ContratoAccesoId, e.TenantOrigenId, e.TrabajadorOrigenId, e.TipoDocumentoId)))
        {
            var cadena = new SustitucionesInbound(grupo.Select(e =>
                (e.Id, e.EvidenciaAnteriorId, EvidenciasInboundProyeccion.EstaAceptada(e))));
            anteriores.UnionWith(cadena._relevadas);
        }
        evidencias.RemoveAll(e => anteriores.Contains(e.Id));
    }
}
