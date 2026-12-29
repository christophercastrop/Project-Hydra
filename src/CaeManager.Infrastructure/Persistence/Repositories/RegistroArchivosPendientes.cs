using CaeManager.Application.Common.Archivos;
using CaeManager.Domain.Common;
using CaeManager.Domain.Retencion;
using CaeManager.Infrastructure.FileStorage;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Infrastructure.Persistence.Repositories;

/// <summary>
/// Con SQL y no con el contexto: un <c>SaveChanges</c> escribiría además lo que otra operación del mismo circuito hubiera
/// dejado a medias, y la hora sería la del servidor web. El <c>TenantId</c> va explícito además de la RLS.
/// </summary>
public sealed class RegistroArchivosPendientes(CaeManagerDbContext dbContext, IServiceProvider? servicios = null)
    : IRegistroArchivosPendientes, IBorradoArchivoPurga
{
    // Los alias de una ruta pueden compartir el archivo físico, incluso en un volumen sin distinción de mayúsculas.
    internal static string CandadoDeArchivo(Guid tenantId, string clave) =>
        $"archivo-purga:{tenantId:N}:{Path.GetFileName(clave.Replace('\\', '/')).ToLowerInvariant()}";

    // Mantiene la exclusión con las versiones que solo conocen la clave del apunte.
    private static string CandadoDeApunte(Guid tenantId, string clave) => $"app.archivo:{tenantId:N}:{clave}";

    internal static async Task BloquearAsync(CaeManagerDbContext contexto, Guid tenantId, string clave, CancellationToken ct)
    {
        if (contexto.Database.CurrentTransaction is null)
            throw new InvalidOperationException("La reserva del archivo exige una transacción.");
        await CandadoTransaccionalDeTenant.TomarAsync(contexto, CandadoDeArchivo(tenantId, clave), ct);
        await CandadoTransaccionalDeTenant.TomarAsync(contexto, CandadoDeApunte(tenantId, clave), ct);
    }

    public async Task<bool> ReservarParaPurgaAsync(Guid tenantId, string clave, CancellationToken cancellationToken)
    {
        if (dbContext.Database.CurrentTransaction is null)
            throw new InvalidOperationException("La reserva del archivo exige una transacción.");
        if (!await CandadoDeTenantConTope.TomarAsync(dbContext, CandadoDeArchivo(tenantId, clave), cancellationToken)
            || !await CandadoDeTenantConTope.TomarAsync(dbContext, CandadoDeApunte(tenantId, clave), cancellationToken))
            throw new TimeoutException("No se pudo bloquear el archivo.");
        return await dbContext.ArchivosPendientesDeReferencia
            .AnyAsync(a => a.TenantId == tenantId && a.Clave == clave, cancellationToken);
    }

    public async Task<bool> BorrarSiLibreAsync(Guid tenantId, Guid solicitudId, string clave,
        Func<CancellationToken, Task> borrar, CancellationToken cancellationToken)
    {
        if (servicios is null || tenantId == Guid.Empty || dbContext.Database.CurrentTransaction is not null
            || System.Transactions.Transaction.Current is not null)
            throw new InvalidOperationException("El borrado necesita una transacción propia después de confirmar la purga.");

        var campos = RecuentoArchivosSinDueno.CamposDelNucleo.Concat(CampoReferenciaArchivo.ParaRecuento(servicios)).ToList();
        var iniciado = false;
        // READ COMMITTED permite ver las referencias confirmadas mientras se esperaba el candado.
        // En la base solo se lee. El borrado físico termina antes de soltar los dos candados.
        return await InstantaneaDeLectura.EjecutarConfirmadaAsync(dbContext, async ct =>
        {
            // Si se pierde la respuesta al cerrar la transacción, no repetir el efecto externo a ciegas.
            if (iniciado) throw new IOException("No se pudo confirmar la eliminación.");
            // El apunte queda incluso tras borrar. Así el próximo guardado tiene que acreditar disponibilidad.
            if (!await ReservarParaPurgaAsync(tenantId, clave, ct))
                return false;

            if (!await dbContext.SolicitudesPurga.AnyAsync(s => s.TenantId == tenantId && s.Id == solicitudId
                    && s.TipoDato == TipoDatoPurgable.Documentos && s.Estado == EstadoSolicitudPurga.Ejecutada
                    && s.ResultadoEjecucion == null, ct))
                throw new InvalidOperationException("No consta la purga documental confirmada y pendiente de resultado.");

            foreach (var campo in campos)
                if (await campo.UsaArchivoAsync(dbContext, tenantId, clave, ct))
                    return false;

            iniciado = true;
            await borrar(ct);
            return true;
        }, cancellationToken);
    }

    public Task ApuntarAsync(Guid tenantId, string clave, CancellationToken cancellationToken) =>
        dbContext.Database.ExecuteSqlAsync($"""
            INSERT INTO "ArchivosPendientesDeReferencia" ("Id", "TenantId", "Clave", "GuardadoEnUtc")
            VALUES ({IdentificadorEntidad.Nuevo()}, {tenantId}, {clave}, clock_timestamp())
            ON CONFLICT ("TenantId", "Clave") DO NOTHING
            """, cancellationToken);
}
