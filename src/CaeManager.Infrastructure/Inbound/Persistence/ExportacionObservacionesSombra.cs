using CaeManager.Domain.Inbound.EvidenciasInbound;
using CaeManager.Infrastructure.Exportacion;
using CaeManager.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Infrastructure.Inbound.Persistence;

internal sealed class ExportacionObservacionesSombra : ILecturaExportacionTenant
{
    public Type Entidad => typeof(ObservacionSombraInbound);

    public IAsyncEnumerable<object> Leer(CaeManagerDbContext contexto, Guid tenantId)
    {
        // El primer cierre posterior del par contrato/documento termina la reserva de esa
        // observación, incluso si se descartó o se materializó la versión que la sustituyó.
        // No resuelve el cotejo. Desde ese cierre la medición excluye nuevas decisiones del PDF.
        var decisiones = ExportacionCompletaTenant.ConsultaDeTenant<VeredictoInbound>(contexto, tenantId)
            .Where(v => (v.Estado == EstadoVeredictoInbound.Materializado || v.Estado == EstadoVeredictoInbound.Descartado)
                && (v.Via == ViaVeredictoInbound.Manual || v.Via == ViaVeredictoInbound.Lote));
        var observaciones = ExportacionCompletaTenant.ConsultaDeTenant<ObservacionSombraInbound>(contexto, tenantId);
        var pendientes = observaciones
            .Where(o => o.OcultaAlGestorCae && !decisiones.Any(v =>
                v.ContratoAccesoId == o.ContratoAccesoId && v.TenantOrigenId == o.TenantOrigenId
                && v.DocumentoOrigenId == o.DocumentoOrigenId && v.RegistradoEnUtc > o.PropuestaEnUtc));
        // Una copia del mismo PDF en otro contrato puede seguir bajo revisión ciega.
        return observaciones.Where(o => !o.OcultaAlGestorCae || !pendientes.Any(p =>
                p.TenantOrigenId == o.TenantOrigenId && p.HuellaOriginalSha256 == o.HuellaOriginalSha256))
            .AsAsyncEnumerable();
    }
}
