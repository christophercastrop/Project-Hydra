using CaeManager.Application.Inbound.AccesoFisico.Bitacora;
using CaeManager.Domain.Inbound.AccesoFisico;
using CaeManager.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;

namespace CaeManager.Infrastructure.Inbound.Persistence;

/// <summary>
/// La bitácora de acceso físico del Tenant TCE activo (filtro de Tenant y RLS). Solo lee y añade: el runtime no tiene
/// <c>UPDATE</c> ni <c>DELETE</c> sobre <c>RegistrosAcceso</c> y un trigger los rechaza (AF-06a).
/// </summary>
public class RegistroAccesoRepository(CaeManagerDbContext dbContext) : IRegistroAccesoRepository
{
    /// <summary>Nombre exacto del índice único de la clave de idempotencia por Tenant (RegistroAccesoConfiguration).</summary>
    internal const string IndiceUnicoClave = "IX_RegistrosAcceso_TenantId_ClaveIdempotencia";

    private const string EspacioCerrojo = "app.registro_acceso_trabajador_centro:";

    public Task<RegistroAcceso?> ObtenerPorClaveAsync(Guid claveIdempotencia, CancellationToken cancellationToken = default) =>
        dbContext.RegistrosAcceso.AsNoTracking().FirstOrDefaultAsync(r => r.ClaveIdempotencia == claveIdempotencia, cancellationToken);

    public Task<bool> CoincideIdentidadDeSalidaAsync(Guid entradaId, Guid credencialId, int serie, bool bloquear, CancellationToken ct)
    {
        if (bloquear && dbContext.Database.CurrentTransaction is null)
            throw new InvalidOperationException("El cotejo de salida bajo bloqueo requiere la transacción del registro.");

        return dbContext.Database.SqlQuery<bool>($"""
            SELECT public.app_inbound_tce_coteja_salida({entradaId}, {credencialId}, {serie}, {bloquear}) AS "Value"
            """).SingleAsync(ct);
    }

    public Task<RegistroAcceso?> UltimoDelTrabajadorEnCentroAsync(
        Guid centroId, Guid tenantOrigenId, Guid trabajadorOrigenId, CancellationToken cancellationToken = default) =>
        dbContext.RegistrosAcceso.AsNoTracking().MovimientosEfectivos()
            .Where(r => r.CentroId == centroId && r.TenantOrigenId == tenantOrigenId && r.TrabajadorOrigenId == trabajadorOrigenId)
            .MasRecientesPrimero()
            .FirstOrDefaultAsync(cancellationToken);

    public Task<RegistroAcceso?> AnteriorDelTrabajadorEnCentroAsync(RegistroAcceso registro, CancellationToken cancellationToken = default) =>
        dbContext.RegistrosAcceso.AsNoTracking().MovimientosEfectivos()
            .Where(r => r.CentroId == registro.CentroId && r.TenantOrigenId == registro.TenantOrigenId
                && r.TrabajadorOrigenId == registro.TrabajadorOrigenId
                && r.Id != registro.Id && r.OcurridoEnUtc <= registro.OcurridoEnUtc)
            .MasRecientesPrimero()
            .FirstOrDefaultAsync(cancellationToken);

    /// <remarks>
    /// Candado de asesoramiento de transacción con espacio propio, como <see cref="BloqueoCarteraUsuario"/>: no depende de que
    /// exista una fila que bloquear (la primera entrada no tiene ninguna) ni pide privilegio de UPDATE sobre la bitácora, que el
    /// runtime no tiene. Una colisión de hash solo serializa de más.
    /// </remarks>
    public Task BloquearDelTrabajadorEnCentroAsync(
        Guid tenantTceId, Guid centroId, Guid tenantOrigenId, Guid trabajadorOrigenId, CancellationToken cancellationToken = default)
    {
        ExigirTransaccion();

        var clave = $"{EspacioCerrojo}{tenantTceId}:{centroId}:{tenantOrigenId}:{trabajadorOrigenId}";
        return dbContext.Database.ExecuteSqlAsync(
            $"SELECT pg_advisory_xact_lock(hashtextextended({clave}, 0))", cancellationToken);
    }

    public Task BloquearVigenciaDelCentroAsync(Guid centroId, CancellationToken cancellationToken = default)
    {
        ExigirTransaccion();
        cancellationToken.ThrowIfCancellationRequested();
        return dbContext.BloquearVigenciaDeCentrosAsync([centroId], paraEntrada: true);
    }

    public async Task<bool> BloquearCredencialAsync(Guid tenantTceId, Guid credencialId, CancellationToken cancellationToken = default)
    {
        ExigirTransaccion();
        var filas = await dbContext.Database.SqlQuery<Guid>($"""
            SELECT "Id" AS "Value" FROM public."CredencialesAcceso"
            WHERE "TenantId" = {tenantTceId} AND "Id" = {credencialId}
            FOR SHARE
            """).ToListAsync(cancellationToken);
        return filas.Count == 1;
    }

    private void ExigirTransaccion()
    {
        // Una instantánea anterior a la espera ocultaría una salida, retirada o regeneración recién confirmada.
        if (dbContext.Database.CurrentTransaction?.GetDbTransaction().IsolationLevel != System.Data.IsolationLevel.ReadCommitted)
            throw new InvalidOperationException("El registro de acceso exige una transacción READ COMMITTED.");
    }

    public void Agregar(RegistroAcceso registro) => dbContext.RegistrosAcceso.Add(registro);

    public async Task<bool> GuardarAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            var centrosDeEntrada = dbContext.ChangeTracker.Entries<RegistroAcceso>()
                .Where(e => e.State == EntityState.Added && e.Entity.Tipo == TipoRegistroAcceso.Entrada)
                .Select(e => e.Entity.CentroId).Distinct().ToArray();
            if (centrosDeEntrada.Length == 0)
                await dbContext.SaveChangesAsync(cancellationToken);
            else
                await dbContext.ConVigenciaDeCentrosAsync(centrosDeEntrada, paraEntrada: true,
                    ct => dbContext.SaveChangesAsync(ct), cancellationToken);
            return true;
        }
        // Solo el índice único de la clave, no cualquier 23505: otra violación de unicidad es un error real y se propaga
        // (mismo criterio que SubencargadoRepository.GuardarObjecionAsync).
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException
        {
            SqlState: PostgresErrorCodes.UniqueViolation, ConstraintName: IndiceUnicoClave
        })
        {
            // La base rechazó el lote entero: ni la fila perdedora ni la auditoría que añadió el interceptor pueden
            // reintentarse en un guardado posterior del circuito.
            ConcurrenciaContexto.DescartarLoteFallido(dbContext);
            return false;
        }
        // IN-44, partes 2b2 y 2c2: la base rechaza el registro de una Empresa contratista que no participa en el contrato, o
        // el que cita una participación anulada (el dominio solo cita la vigente, ya empezada, que no se anula: defensa en
        // profundidad). Sube como error de dominio y el lote se descarta para que el siguiente guardado no lo reintente.
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException
        {
            SqlState: PostgresErrorCodes.ForeignKeyViolation, ConstraintName: RegistroAccesoConfiguration.FkParticipacion
        })
        {
            ConcurrenciaContexto.DescartarLoteFallido(dbContext);
            throw new RegistroSinParticipacionException(ex);
        }
    }
}
