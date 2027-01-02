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
        var candidatos = pendientes.Where(p => p.Estado == EstadoPendienteValidacionInbound.PendienteDeVeredicto
            && p.IndexadoEnUtc <= corte);
        // Se resuelve la entrada concreta del índice. Una segunda entrada de la misma subida
        // puede ser posterior al veredicto. La igualdad de Trabajador admite dos nulos (Empresa).
        var resueltos =
            from v in veredictos
            join e in evidencias on v.EvidenciaId equals (Guid?)e.Id
            join c in contratos on v.ContratoAccesoId equals c.Id
            join p in candidatos on new { e.TenantId, e.ContratoAccesoId, e.DocumentoOrigenId }
                equals new { p.TenantId, p.ContratoAccesoId, p.DocumentoOrigenId }
            where v.Estado == EstadoVeredictoInbound.Materializado && v.MaterializadoEnUtc <= corte
                && v.MaterializadoEnUtc >= v.EfectivoDesdeUtc
                && v.TenantId == c.TenantId && e.TenantId == c.TenantId && e.ContratoAccesoId == c.Id
                && v.TenantOrigenId == c.TenantContratistaId && v.TenantOrigenId == e.TenantOrigenId
                && v.DocumentoOrigenId == e.DocumentoOrigenId && v.TipoDocumentoId == e.TipoDocumentoId
                && !e.SoloConclusionAptitud && e.SubidoEnUtc != null && e.SubidoEnUtc <= v.RegistradoEnUtc
                && v.HuellaOriginalSha256 != null && v.HuellaOriginalSha256 == e.HuellaSha256
                && e.TrabajadorOrigenId == p.TrabajadorOrigenId && e.TipoDocumentoId == p.TipoDocumentoId
                && e.SubidoEnUtc == p.SubidoEnUtc && v.MaterializadoEnUtc >= p.IndexadoEnUtc
            select (Guid?)p.Id;

        return from p in candidatos
               join id in resueltos on (Guid?)p.Id equals id into coincidencias
               from id in coincidencias.DefaultIfEmpty()
               where id == null
               select p;
    }
}
