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
        // El primer cierre del original o de un sucesor termina la reserva, sin resolver el cotejo.
        var observaciones = ExportacionCompletaTenant.ConsultaDeTenant<ObservacionSombraInbound>(contexto, tenantId);
        var pendientes = observaciones
            .Where(o => o.OcultaAlGestorCae && CaeManagerDbContext.CierreReservaSombra(o.Id) == null);
        // Una copia del mismo PDF en otro contrato puede seguir bajo revisión ciega.
        return observaciones.Where(o => !o.OcultaAlGestorCae || !pendientes.Any(p =>
                p.TenantOrigenId == o.TenantOrigenId && p.HuellaOriginalSha256 == o.HuellaOriginalSha256))
            .AsAsyncEnumerable();
    }
}
