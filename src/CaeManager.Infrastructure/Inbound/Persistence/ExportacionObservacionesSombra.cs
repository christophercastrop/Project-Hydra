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
        // La decisión ha de existir ya en la misma instantánea del ZIP. Un veredicto deshecho,
        // descartado o de otra versión del PDF no levanta la reserva.
        var decisiones = ExportacionCompletaTenant.ConsultaDeTenant<VeredictoInbound>(contexto, tenantId)
            .Where(v => v.Estado == EstadoVeredictoInbound.Materializado
                && (v.Via == ViaVeredictoInbound.Manual || v.Via == ViaVeredictoInbound.Lote));
        var observaciones = ExportacionCompletaTenant.ConsultaDeTenant<ObservacionSombraInbound>(contexto, tenantId);
        var pendientes = observaciones
            .Where(o => o.OcultaAlGestorCae && !decisiones.Any(v =>
                v.ContratoAccesoId == o.ContratoAccesoId && v.TenantOrigenId == o.TenantOrigenId
                && v.DocumentoOrigenId == o.DocumentoOrigenId && v.TipoDocumentoId == o.TipoDocumentoId
                && v.HuellaOriginalSha256 == o.HuellaOriginalSha256 && v.FechaEmisionVista == o.FechaEmision
                && v.FechaVencimientoVista == o.FechaVencimiento && v.RegistradoEnUtc > o.PropuestaEnUtc));
        // Una copia del mismo PDF en otro contrato puede seguir bajo revisión ciega.
        return observaciones.Where(o => !o.OcultaAlGestorCae || !pendientes.Any(p =>
                p.TenantOrigenId == o.TenantOrigenId && p.HuellaOriginalSha256 == o.HuellaOriginalSha256))
            .AsAsyncEnumerable();
    }
}
