using CaeManager.Application.Integraciones.Commands.ConectarBuzonMicrosoft365;
using CaeManager.Domain.Integraciones;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace CaeManager.Infrastructure.Persistence.Repositories;

public class ReclamacionBuzonIntegracionRepository(CaeManagerDbContext dbContext) : IReclamacionBuzonIntegracionRepository
{
    public const string IndiceUnicoBuzonEmail = "IX_ReclamacionesBuzonIntegracion_BuzonEmail";
    public const string IndiceUnicoIdentidadBuzon = "IX_ReclamacionesBuzonIntegracion_IdentidadBuzon";

    public Task<ReclamacionBuzonIntegracion?> ObtenerPorConexionAsync(Guid conexionIntegracionId, CancellationToken cancellationToken = default) =>
        dbContext.ReclamacionesBuzonIntegracion.FirstOrDefaultAsync(r => r.ConexionIntegracionId == conexionIntegracionId, cancellationToken);

    public async Task<ReclamacionBuzonIntegracion?> ObtenerActualPorConexionAsync(
        Guid conexionIntegracionId, CancellationToken cancellationToken = default) =>
        (await dbContext.ListarActualesAsync(
            dbContext.ReclamacionesBuzonIntegracion, r => r.ConexionIntegracionId == conexionIntegracionId, cancellationToken))
        .FirstOrDefault();

    /// <summary>
    /// Restricción de exclusión de la guarda transitoria (ver
    /// <see cref="ReclamacionBuzonIntegracion.CuentaParaGuardaTransitoria"/>): una reclamación de buzón compartido no
    /// convive con ninguna heredada sin identidad que cuente. La crea la migración 20261111150000.
    /// </summary>
    public const string RestriccionGuardaTransitoria = "EX_ReclamacionesBuzonIntegracion_GuardaTransitoriaCompartidos";

    public void Reclamar(ReclamacionBuzonIntegracion reclamacion) => dbContext.ReclamacionesBuzonIntegracion.Add(reclamacion);

    public async Task<IReadOnlyList<ReclamacionBuzonIntegracion>> ObtenerQueCuentanParaGuardaTransitoriaAsync(
        CancellationToken cancellationToken = default) =>
        await dbContext.ReclamacionesBuzonIntegracion
            .Where(r => r.IdentidadBuzon == null && r.FueraDeGuardaTransitoriaUtc == null)
            .ToListAsync(cancellationToken);

    public async Task<ResultadoReclamacionBuzon> GuardarCambiosSiBuzonLibreAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            await dbContext.SaveChangesAsync(cancellationToken);
            return ResultadoReclamacionBuzon.Guardada;
        }
        // La guarda transitoria, también por su nombre: 23P01 es la violación de una restricción de exclusión.
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException
        {
            SqlState: "23P01"
        } pg && pg.ConstraintName == RestriccionGuardaTransitoria)
        {
            dbContext.ChangeTracker.Clear();
            return ResultadoReclamacionBuzon.AltaCompartidaEnPausa;
        }
        // Comprobar el nombre de la restricción (mismo patrón que
        // ExpiracionAsignacionesHostedService.GuardarODejarComoEstabaAsync) y no
        // cualquier 23505. A diferencia de
        // OperacionImportacionRepository.GuardarSiOperacionNuevaAsync, aquí no
        // hay relectura que convierta otra violación en el mismo desenlace
        // (#1992): una violación de unicidad distinta en el mismo
        // SaveChangesAsync (p. ej. el nombre de la conexión) es un error real
        // del plan, no la guarda de buzón, y debe propagarse tal cual.
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException
        {
            SqlState: "23505"
        } pg && pg.ConstraintName is IndiceUnicoBuzonEmail or IndiceUnicoIdentidadBuzon)
        {
            // Un SaveChangesAsync fallido no revierte el estado Added de las
            // entidades en memoria — solo la transacción de la base de
            // datos. Sin este Clear(), la ConexionIntegracion/CredencialIntegracion/
            // SuscripcionWebhook del mismo Unit of Work compartido quedarían
            // marcadas para guardar en el siguiente SaveChangesAsync, aunque
            // nada de eso llegó a persistirse aquí.
            dbContext.ChangeTracker.Clear();
            return ResultadoReclamacionBuzon.BuzonYaReclamado;
        }
        // El alta puede explicar este conflicto de nombre sin confundirlo con
        // la reclamación global. Para los demás llamadores sigue siendo un fallo de guardado.
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException
        {
            SqlState: "23505", ConstraintName: "IX_ConexionesIntegracion_TenantId_Nombre"
        })
        {
            dbContext.ChangeTracker.Clear();
            throw new NombreConexionOcupadoException(ex);
        }
        // Cualquier otro fallo de SaveChangesAsync es un error real del
        // plan y debe propagarse tal cual — pero el mismo razonamiento del
        // Clear() de arriba aplica: sin él, el DbContext (scoped por
        // circuito Blazor, no por request) arrastraría las entidades Added
        // de este intento fallido a la siguiente operación del mismo
        // circuito (hallazgo de la revisión Codex sobre PR #820).
        catch (DbUpdateException)
        {
            dbContext.ChangeTracker.Clear();
            throw;
        }
    }

    public async Task LiberarAsync(Guid conexionIntegracionId, CancellationToken cancellationToken = default)
    {
        var reclamacion = await dbContext.ReclamacionesBuzonIntegracion
            .FirstOrDefaultAsync(r => r.ConexionIntegracionId == conexionIntegracionId, cancellationToken);
        if (reclamacion is not null)
            dbContext.ReclamacionesBuzonIntegracion.Remove(reclamacion);
    }
}
