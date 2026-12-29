using CaeManager.Application.Common;
using CaeManager.Application.Tenants;
using CaeManager.Infrastructure.Coordinacion;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace CaeManager.Infrastructure.FileStorage;

/// <summary>
/// Trabajo programado de <see cref="RecuentoArchivosSinDueno"/>: con <see cref="RecuentoArchivosSinDuenoOptions.Activo"/>, el
/// líder recorre los Tenants propietarios de uno en uno, cada uno en su ámbito, y deja en el registro cuántos archivos hay en
/// cada caso, sin claves ni nombres. Al terminar anota cuántos Tenants contó y cuántos fallaron: uno sin archivos apuntados no
/// deja cifras propias, y sin esa línea no se distinguiría de uno que no se contó. Recorre también los suspendidos, cuyos archivos siguen en el almacén. No borra nada.
/// </summary>
public sealed class RecuentoArchivosSinDuenoHostedService(
    IServiceScopeFactory ambitoFactory,
    IEleccionLiderService eleccionLider,
    IOptions<RecuentoArchivosSinDuenoOptions> opciones,
    ILogger<RecuentoArchivosSinDuenoHostedService> logger)
    : BackgroundService
{
    public const string NombreLider = "recuento-archivos-sin-dueno";
    internal static readonly TimeSpan IntervaloMinimo = TimeSpan.FromMinutes(1);
    internal static readonly TimeSpan IntervaloMaximo = TimeSpan.FromDays(7);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!opciones.Value.Activo)
            return;

        using var ambitoActor = AmbitoActorAuditoria.EstablecerSistema();

        using var temporizador = new PeriodicTimer(IntervaloEfectivo(opciones.Value));
        do
        {
            try
            {
                await eleccionLider.IntentarEjecutarComoLiderAsync(NombreLider, ContarTodosAsync, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                logger.LogError("Falló un ciclo del recuento de archivos sin dueño. {Diagnostico}", DiagnosticoExcepcion.Describir(ex));
            }
        }
        while (await temporizador.WaitForNextTickAsync(stoppingToken));
    }

    /// <summary>Con techo: «60» en la configuración son 60 días, más de lo que admite el temporizador.</summary>
    internal static TimeSpan IntervaloEfectivo(RecuentoArchivosSinDuenoOptions opciones) =>
        opciones.Intervalo < IntervaloMinimo ? IntervaloMinimo
        : opciones.Intervalo > IntervaloMaximo ? IntervaloMaximo
        : opciones.Intervalo;

    private async Task ContarTodosAsync(CancellationToken stoppingToken)
    {
        List<Guid> tenants;
        using (var ambito = ambitoFactory.CreateScope())
        {
            tenants = await ambito.ServiceProvider.GetRequiredService<ITenantsQueryContext>()
                .Tenants.Select(t => t.Id).ToListAsync(stoppingToken);
        }

        var fallidos = 0;
        foreach (var tenantId in tenants)
        {
            stoppingToken.ThrowIfCancellationRequested();
            try
            {
                await ContarTenantAsync(tenantId, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                fallidos++;
                logger.LogError(
                    "Falló el recuento de archivos sin dueño del Tenant propietario {TenantId}; se sigue con el resto. {Diagnostico}",
                    tenantId, DiagnosticoExcepcion.Describir(ex));
            }
        }

        logger.LogInformation(
            "Recuento de archivos sin dueño terminado: {TenantsContados} Tenants contados, {TenantsConFallo} con fallo.",
            tenants.Count - fallidos, fallidos);
    }

    private async Task ContarTenantAsync(Guid tenantId, CancellationToken stoppingToken)
    {
        using var ambitoTenant = AmbitoTenantExplicito.Establecer(tenantId);
        using var ambito = ambitoFactory.CreateScope();
        var resultado = await ambito.ServiceProvider.GetRequiredService<RecuentoArchivosSinDueno>().ContarAsync(tenantId, stoppingToken);

        if (resultado.Total > 0)
            logger.LogInformation(
                "Archivos apuntados hace más de 24 h del Tenant propietario {TenantId}: {EnUso} en uso, {SinDueno} sin dueño, {SoloApuntados} apuntados sin archivo, {VersionesAnteriores} versiones anteriores de un Documento, {SoloEnAuditoria} solo en la auditoría.",
                tenantId, resultado.EnUso + resultado.EnUsoSinArchivo, resultado.SinDueno, resultado.SoloApuntado, resultado.VersionAnterior, resultado.SoloEnAuditoria);
        if (resultado.EnUsoSinArchivo > 0)
            logger.LogWarning(
                "De los archivos en uso del Tenant propietario {TenantId}, {EnUsoSinArchivo} no están en el almacén.",
                tenantId, resultado.EnUsoSinArchivo);
    }
}
