using CaeManager.Domain.Alertas;
using CaeManager.Infrastructure.Persistence;
using CaeManager.Infrastructure.Persistence.Configurations;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace CaeManager.Infrastructure.Alertas;

internal enum EstadoReserva { Nueva, Confirmada, Incierta }

internal interface IRegistroResumen
{
    Task<EstadoReserva> ReservarAsync(Guid tenant, DateOnly dia, string huella, CancellationToken ct);
    Task FinalizarAsync(Guid tenant, DateOnly dia, string huella, bool aceptado, CancellationToken ct);
}

internal sealed class RegistroResumen(CaeManagerDbContext db) : IRegistroResumen
{
    private IQueryable<EntregaResumenVencimientos> Buscar(Guid tenant, DateOnly dia, string huella) =>
        db.Set<EntregaResumenVencimientos>().Where(e =>
            e.TenantId == tenant && e.DiaNegocio == dia && e.HuellaDestinatario == huella);

    public async Task<EstadoReserva> ReservarAsync(Guid tenant, DateOnly dia, string huella, CancellationToken ct)
    {
        if (db.TenantPropietarioId != tenant || db.Database.CurrentTransaction is not null)
            throw new InvalidOperationException("La reserva requiere el Tenant propietario y una confirmación independiente.");

        var consulta = Buscar(tenant, dia, huella).AsNoTracking();
        var anterior = await consulta.SingleOrDefaultAsync(ct);
        if (anterior is { Confirmada: true }) return EstadoReserva.Confirmada;
        if (anterior is { Reintentable: false }) return EstadoReserva.Incierta;

        var fila = anterior ?? new EntregaResumenVencimientos(dia, huella);
        if (anterior is null)
            db.Add(fila);
        else
        {
            // Solo una instancia puede cambiar el testigo de reintento de verdadero a falso.
            db.Attach(fila);
            fila.ReservarDeNuevo();
        }
        try
        {
            await db.SaveChangesAsync(ct);
            return EstadoReserva.Nueva;
        }
        catch (DbUpdateConcurrencyException) when (anterior is not null)
        {
            db.Entry(fila).State = EntityState.Detached;
            return EstadoReserva.Incierta;
        }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException
        { SqlState: PostgresErrorCodes.UniqueViolation, ConstraintName: EntregaResumenVencimientosConfiguration.Indice })
        {
            db.Entry(fila).State = EntityState.Detached;
            return await consulta.AnyAsync(e => e.Confirmada, ct) ? EstadoReserva.Confirmada : EstadoReserva.Incierta;
        }
    }

    public async Task FinalizarAsync(Guid tenant, DateOnly dia, string huella, bool aceptado, CancellationToken ct)
    {
        var fila = await Buscar(tenant, dia, huella).SingleAsync(ct);
        fila.Finalizar(aceptado);
        await db.SaveChangesAsync(ct);
        db.Entry(fila).State = EntityState.Detached;
    }
}
