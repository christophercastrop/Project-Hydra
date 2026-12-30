using CaeManager.Application.Inbound.AccesoFisico.Presentes;
using CaeManager.Application.Inbound.ContratosAcceso;
using CaeManager.Domain.Inbound.ContratosAcceso;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Infrastructure.Persistence;

public partial class CaeManagerDbContext
{
    private sealed record AccesoPorParticipacion(Guid TenantOrigenId, Guid TrabajadorId);

    private static IQueryable<AccesoPorParticipacion> AfectadosPorRetirada(Guid contratoId, Guid participacionId) =>
        throw new InvalidOperationException("El recuento de retirada solo se ejecuta en PostgreSQL.");

    private static void MapearAccesoPorParticipacion(ModelBuilder builder)
    {
        builder.Entity<AccesoPorParticipacion>().HasNoKey().ToTable((string?)null);
        builder.HasDbFunction(() => AfectadosPorRetirada(default, default))
            .HasSchema("public").HasName("app_inbound_tce_acceso_por_participacion");
    }

    async Task<EfectoRetiradaParticipacionDto?> IContratosAccesoQueryContext.ContarEfectoRetiradaAsync(
        ContratoAcceso contrato, Guid participacionId, CancellationToken cancellationToken)
    {
        if (TenantPropietarioId is not { } tenant || tenant == Guid.Empty || contrato.TenantId != tenant)
            return null;

        // Una sola sentencia. El último movimiento se decide en todo el Centro, antes de filtrar
        // por contrato. Una salida posterior o una entrada por otra vía no cuentan como presencia aquí.
        var abiertas = PresentesAhora.EntradasAbiertas(this, contrato.CentroId)
            .Where(e => e.ContratoAccesoId == contrato.Id);
        // Un contrato cambiado o ya invisible no produce filas. Si sigue como se vio pero no
        // hay afectados, la unión exterior conserva una fila sin Trabajador.
        var afectados = ContratosAcceso.Where(c => c.TenantId == tenant && c.Id == contrato.Id && c.Version == contrato.Version)
            .SelectMany(c => AfectadosPorRetirada(c.Id, participacionId).DefaultIfEmpty())
            .Select(a => new { Tenant = (Guid?)a!.TenantOrigenId, Trabajador = (Guid?)a!.TrabajadorId }).Distinct();
        var dentro = await afectados.Select(a => a.Trabajador == null ? (bool?)null : abiertas.Any(e =>
                e.TenantOrigenId == a.Tenant && e.TrabajadorOrigenId == a.Trabajador))
            .ToListAsync(cancellationToken);
        if (dentro.Count == 0) return null;
        return new(dentro.Count(presente => presente.HasValue), dentro.Count(presente => presente == true));
    }
}
