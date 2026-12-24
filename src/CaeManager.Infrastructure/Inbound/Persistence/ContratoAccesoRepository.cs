using CaeManager.Domain.Inbound.ContratosAcceso;
using CaeManager.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace CaeManager.Infrastructure.Inbound.Persistence;

/// <summary>
/// Sin <c>Eliminar</c> físico, a diferencia de <see cref="ProyectoRepository"/>: el contrato de acceso solo se da de baja
/// con soft delete (<c>MarcarComoEliminado</c>), y el rol de runtime no tiene DELETE sobre la tabla.
/// </summary>
public class ContratoAccesoRepository(CaeManagerDbContext dbContext) : IContratoAccesoRepository
{
    public Task BloquearVigenciaDelCentroAsync(Guid centroId, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (dbContext.Database.CurrentTransaction?.GetDbTransaction().IsolationLevel != System.Data.IsolationLevel.ReadCommitted)
            throw new InvalidOperationException("La transición del contrato requiere una transacción READ COMMITTED.");
        return dbContext.BloquearVigenciaDeCentrosAsync([centroId], paraEntrada: false, ct);
    }

    public Task<ContratoAcceso?> ObtenerPorIdAsync(Guid id, CancellationToken cancellationToken = default) =>
        dbContext.ContratosAcceso.FirstOrDefaultAsync(c => c.Id == id, cancellationToken);

    public Task<ContratoAcceso?> ReleerPorIdAsync(Guid id, CancellationToken cancellationToken = default)
    {
        SoltarContratoYParticipaciones(id);
        return ObtenerPorIdAsync(id, cancellationToken);
    }

    public Task<ContratoAcceso?> ReleerConParticipacionesPorIdAsync(Guid id, CancellationToken cancellationToken = default)
    {
        SoltarContratoYParticipaciones(id);
        return ObtenerConParticipacionesPorIdAsync(id, cancellationToken);
    }

    // EF volvería a asociar las participaciones seguidas a la nueva instancia del contrato.
    // Duplicación deliberada para que VinculoContratoPorCifEnBase mantenga todo acceso a su contexto dentro de la clase guardada.
    private void SoltarContratoYParticipaciones(Guid id)
    {
        var contrato = dbContext.ChangeTracker.Entries<ContratoAcceso>().FirstOrDefault(e => e.Entity.Id == id);
        var participaciones = dbContext.ChangeTracker.Entries<ParticipacionContratoAcceso>()
            .Where(e => e.Entity.ContratoAccesoId == id).ToList();
        if (contrato is { State: not EntityState.Unchanged } || participaciones.Any(e => e.State != EntityState.Unchanged))
            throw new InvalidOperationException("El contrato de acceso o sus participaciones tienen cambios sin guardar y no se pueden releer.");

        foreach (var participacion in participaciones)
            participacion.State = EntityState.Detached;
        if (contrato is not null)
            contrato.State = EntityState.Detached;
    }

    // FOR SHARE y no FOR UPDATE: dos escritores del mismo contrato no se esperan entre sí, y el FOR KEY SHARE de las claves
    // foráneas de sus filas nuevas tampoco. Sí espera cualquier UPDATE del contrato, en los dos sentidos. Mismo patrón que
    // BloqueoEmpresaContratistaDelAtajoEnBase: la RLS del Tenant activo acota la fila bloqueada.
    public async Task<ContratoAcceso?> ObtenerBloqueandoCierreAsync(Guid id, CancellationToken cancellationToken = default)
    {
        if (dbContext.Database.CurrentTransaction is null)
            throw new InvalidOperationException(
                "El contrato de acceso se bloquea frente al cierre dentro de la transacción del Command; sin ella el bloqueo no duraría.");

        // EF devolvería una instancia ya seguida tal como se leyó antes del bloqueo: se suelta para volver a leerla.
        // Con cambios pendientes no se puede soltar sin perderlos.
        var seguido = dbContext.ChangeTracker.Entries<ContratoAcceso>().FirstOrDefault(e => e.Entity.Id == id);
        if (seguido is not null)
        {
            if (seguido.State != EntityState.Unchanged)
                throw new InvalidOperationException("El contrato de acceso tiene cambios sin guardar y no se puede releer bloqueado.");
            seguido.State = EntityState.Detached;
        }

        var bloqueadas = await dbContext.Database.SqlQuery<Guid>($"""
            SELECT "Id" AS "Value" FROM "ContratosAcceso"
            WHERE "Id" = {id}
            FOR SHARE
            """).ToListAsync(cancellationToken);

        // Sin la fila bloqueada no hay serialización que dar, aunque una lectura posterior la viera (la fila aparece entre
        // las dos sentencias): se responde como si no existiera y quien llama falla cerrado con «no encontrado» (Codex
        // sobre 5213cca8f, hallazgo P2). Mismo patrón que DocumentoRepository.
        if (bloqueadas.Count != 1)
            return null;

        // Después del bloqueo: en READ COMMITTED la lectura toma una instantánea posterior a la espera.
        return await ObtenerPorIdAsync(id, cancellationToken);
    }

    public Task<bool> ComprobarAsignacionBloqueandoRetiradaAsync(
        Guid contratoId, Guid trabajadorId, CancellationToken cancellationToken = default)
    {
        if (dbContext.Database.CurrentTransaction is null)
            throw new InvalidOperationException("La asignación se bloquea dentro de la transacción del marcado.");

        return dbContext.ContratosAcceso.AnyAsync(c => c.Id == contratoId
            && CaeManagerDbContext.TrabajadorAsignadoAlContrato(c.Id, trabajadorId), cancellationToken);
    }

    public Task<ContratoAcceso?> ObtenerConParticipacionesPorIdAsync(Guid id, CancellationToken cancellationToken = default) =>
        dbContext.ContratosAcceso.Include(c => c.Participaciones).FirstOrDefaultAsync(c => c.Id == id, cancellationToken);

    public async Task<IReadOnlyList<ContratoAcceso>> ReleerAbiertosDelGeneralAsync(
        Guid contratoGeneralId, Guid? excepto = null, CancellationToken cancellationToken = default)
    {
        var ids = await dbContext.ContratosAcceso.AsNoTracking()
            .Where(c => c.ContratoGeneralId == contratoGeneralId && c.Id != excepto && c.FechaCierreReal == null
                && (c.Estado == EstadoContratoAcceso.PendienteDeConfirmar || c.Estado == EstadoContratoAcceso.Activo
                    || c.Estado == EstadoContratoAcceso.Suspendido))
            .OrderBy(c => c.Id).Select(c => c.Id).ToListAsync(cancellationToken);
        foreach (var id in ids)
            SoltarContratoYParticipaciones(id);
        return await dbContext.ContratosAcceso.Include(c => c.Participaciones)
            .Where(c => ids.Contains(c.Id)).OrderBy(c => c.Id).ToListAsync(cancellationToken);
    }

    public void Agregar(ContratoAcceso contrato) => dbContext.ContratosAcceso.Add(contrato);
}
