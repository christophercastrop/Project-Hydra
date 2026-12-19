using CaeManager.Domain.Inbound.ContratosAcceso;
using CaeManager.Domain.Inbound.EvidenciasInbound;
using CaeManager.Domain.Inbound.PendientesValidacion;

namespace CaeManager.Application.Inbound.ContratosAcceso.PendientesValidacion;

/// <summary>
/// Durante el desfase entre B-22 y el índice B-21 solo una materialización acreditada de esta misma
/// subida permite ignorar la entrada. La consulta se compone en SQL sin copiar datos ni cambiar el índice.
/// </summary>
internal static class PendientesSinVeredicto
{
    internal static IQueryable<PendienteValidacionInbound> AlCorte(
        IQueryable<PendienteValidacionInbound> pendientes, IQueryable<ContratoAcceso> contratos,
        IQueryable<EvidenciaInbound> evidencias, IQueryable<VeredictoInbound> veredictos, DateTime corte)
    {
        // Al revalidar cambian el autor y la fecha de validación de la evidencia. La materialización
        // y la identidad de la subida permanecen. Una nueva entrada posterior abre otro ciclo.
        var resueltos =
            from v in veredictos
            join e in evidencias on v.EvidenciaId equals (Guid?)e.Id
            join c in contratos on v.ContratoAccesoId equals c.Id
            where v.Estado == EstadoVeredictoInbound.Materializado && v.MaterializadoEnUtc <= corte
                && v.MaterializadoEnUtc >= v.EfectivoDesdeUtc
                && v.TenantId == c.TenantId && e.TenantId == c.TenantId && e.ContratoAccesoId == c.Id
                && v.TenantOrigenId == c.TenantContratistaId && v.TenantOrigenId == e.TenantOrigenId
                && v.DocumentoOrigenId == e.DocumentoOrigenId && v.TipoDocumentoId == e.TipoDocumentoId
                && !e.SoloConclusionAptitud && e.SubidoEnUtc != null && e.SubidoEnUtc <= v.RegistradoEnUtc
                && v.HuellaOriginalSha256 != null && v.HuellaOriginalSha256 == e.HuellaSha256
            select new
            {
                e.TenantId,
                e.ContratoAccesoId,
                e.DocumentoOrigenId,
                e.TrabajadorOrigenId,
                e.TipoDocumentoId,
                e.SubidoEnUtc,
                v.MaterializadoEnUtc
            };

        return pendientes.Where(p => p.Estado == EstadoPendienteValidacionInbound.PendienteDeVeredicto
            && p.IndexadoEnUtc <= corte && !resueltos.Any(r => r.TenantId == p.TenantId
                && r.ContratoAccesoId == p.ContratoAccesoId && r.DocumentoOrigenId == p.DocumentoOrigenId
                && r.TrabajadorOrigenId == p.TrabajadorOrigenId && r.TipoDocumentoId == p.TipoDocumentoId
                && r.SubidoEnUtc == p.SubidoEnUtc && r.MaterializadoEnUtc >= p.IndexadoEnUtc));
    }
}
