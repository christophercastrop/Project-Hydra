using CaeManager.Application.BandejaSalida;
using CaeManager.Application.Inbound.ContratosAcceso.Cumplimiento;
using CaeManager.Domain.Inbound.ContratosAcceso;
using CaeManager.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Infrastructure.Inbound.Cumplimiento;

/// <summary>Publica el recálculo diario de los contratos del Tenant TCE.</summary>
internal sealed class PublicadorCumplimientoInbound(CaeManagerDbContext contexto, IBandejaSalidaEventos bandeja,
    IClavesDeBandejaSalida claves)
{
    public async Task PublicarAsync(DateOnly hoy, CancellationToken cancellationToken)
    {
        // shortcut: un hecho neutro por contrato y día para arranque y cambios sin evento propio, acotar al activar más productores
        var activos = contexto.ContratosAcceso.Where(c => c.Estado == EstadoContratoAcceso.Activo)
            .Where(ContratoAcceso.EstaVigenteEn(hoy))
            .Where(c => c.Participaciones.Any(p => p.TenantContratistaId != null)).Select(c => c.Id);
        var materializados = contexto.EstadosCumplimientoInbound.Where(e => e.Estado != null).Select(e => e.ContratoAccesoId);
        // Una pasada de 03 no acredita que se haya comprobado la fecha de exigencia específica.
        // Conservamos también la distinción por origen si cambia durante el mismo día.
        var contratos = await activos.Union(materializados)
            .Select(id => new
            {
                Id = id,
                OrigenDistinto = contexto.ParticipacionesContratoAcceso.Any(p =>
                    p.ContratoAccesoId == id && p.TenantContratistaId != null && !p.EstaEliminado
                    && p.FechaAlta <= hoy && (p.Estado == EstadoParticipacionContrato.Activa
                        || (p.Estado == EstadoParticipacionContrato.Retirada && hoy < p.FechaRetirada))
                    && contexto.EvidenciasInbound.Any(e => e.ContratoAccesoId == id && e.TenantOrigenId != p.TenantContratistaId))
            }).ToListAsync(cancellationToken);
        foreach (var lote in contratos.Chunk(500))
        {
            var eventos = lote.Select(c => new RecalcularCumplimientoInbound(c.Id, c.OrigenDistinto
                ? $"dia:exigencia-04:origen-2:{hoy.DayNumber}:{c.Id:N}"
                : $"dia:exigencia-04:{hoy.DayNumber}:{c.Id:N}")).ToList();
            var registrados = await claves.YaRegistradasAsync(RecalcularCumplimientoInbound.TipoEstable,
                eventos.Select(e => e.ClaveIdempotencia).ToList(), cancellationToken);
            foreach (var evento in eventos.Where(e => !registrados.Contains(e.ClaveIdempotencia)))
                bandeja.Registrar(evento);

            await contexto.SaveChangesAsync(cancellationToken);
            contexto.ChangeTracker.Clear();
        }
    }
}
