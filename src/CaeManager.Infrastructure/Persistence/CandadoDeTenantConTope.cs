using CaeManager.Infrastructure.EstadoMaterializado;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Infrastructure.Persistence;

/// <summary>
/// Toma un candado de asesoramiento de transacción de un Tenant esperando como mucho <see cref="TopeDeEspera"/>. Lo usan
/// <see cref="CandadoEmpresaPropia"/> y <see cref="SerializacionAltasAcreditacionEmpresa"/>, que una importación puede retener
/// medio minuto.
/// </summary>
/// <remarks>
/// El tope es solo de esta espera: tomado el candado vuelve el <c>lock_timeout</c> que hubiera, y la operación que lo tiene no
/// queda limitada. Es menor que el tiempo de espera del comando (30 s). Agotado, PostgreSQL responde 55P03 y aquí se devuelve
/// <c>false</c>; propagado, la estrategia de reintentos lo trataría como transitorio y repetiría la espera varias veces. La
/// transacción queda anulada: quien la abrió tiene que deshacerla, como ante cualquier <c>Result</c> fallido. Quien toma los
/// dos candados puede esperar un tope por cada uno, salvo que comparta el tiempo de espera del lote.
/// </remarks>
internal static class CandadoDeTenantConTope
{
    private static readonly TimeSpan TopeDeEspera = TimeSpan.FromSeconds(20);

    // Misma clave en las altas con acreditación, las bajas de Centros de Trabajo y el cierre mensual.
    internal static Task<bool> TomarAsignacionesAsync(CaeManagerDbContext dbContext, Guid tenantId, CancellationToken ct) =>
        TomarAsync(dbContext, "app.altas_acreditacion_empresa:" + tenantId, ct);

    /// <returns><c>false</c> si otra operación lo retuvo más que el tope.</returns>
    internal static Task<bool> TomarAsync(CaeManagerDbContext dbContext, string clave, CancellationToken cancellationToken) =>
        TomarAsync(dbContext, clave, TimeSpan.Zero, cancellationToken);

    internal static async Task<bool> TomarAsync(
        CaeManagerDbContext dbContext, string clave, TimeSpan transcurrido, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var restante = TopeDeEspera - transcurrido;
        // PostgreSQL interpreta 0 como espera ilimitada.
        if (restante < TimeSpan.FromMilliseconds(1)) return false;
        var tope = transcurrido == TimeSpan.Zero
            ? $"{(int)TopeDeEspera.TotalSeconds}s"
            : $"{(int)restante.TotalMilliseconds}ms";
        try
        {
            var topeAnterior = await CerrojosEstadoMaterializado.FijarTopeDeEsperaAsync(dbContext, tope);
            await dbContext.Database.ExecuteSqlAsync(
                $"SELECT pg_advisory_xact_lock(hashtextextended({clave}, 0))", cancellationToken);
            await CerrojosEstadoMaterializado.FijarTopeDeEsperaAsync(dbContext, topeAnterior);
            return true;
        }
        catch (Exception ex) when (BloqueoAccesoEfectivo.EsEsperaAgotada(ex))
        {
            return false;
        }
    }
}
