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
        var contratos = await activos.Union(materializados).ToListAsync(cancellationToken);
        foreach (var lote in contratos.Chunk(500))
        {
            var eventos = lote.Select(id => new RecalcularCumplimientoInbound(id, $"dia:{hoy.DayNumber}:{id:N}")).ToList();
            var registrados = await claves.YaRegistradasAsync(RecalcularCumplimientoInbound.TipoEstable,
                eventos.Select(e => e.ClaveIdempotencia).ToList(), cancellationToken);
            foreach (var evento in eventos.Where(e => !registrados.Contains(e.ClaveIdempotencia)))
                bandeja.Registrar(evento);

            await contexto.SaveChangesAsync(cancellationToken);
            contexto.ChangeTracker.Clear();
        }
    }
}
