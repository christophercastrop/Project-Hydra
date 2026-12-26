using CaeManager.Domain.Common;
using CaeManager.Application.Common;
using CaeManager.Application.Configuracion;
using CaeManager.Application.Tenants;
using CaeManager.Application.VigilanciaNormativa;
using CaeManager.Domain.Tenants;
using CaeManager.Domain.VigilanciaNormativa;
using CaeManager.Infrastructure.Autorizacion;
using CaeManager.Infrastructure.Configuracion;
using CaeManager.Infrastructure.Coordinacion;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace CaeManager.Infrastructure.VigilanciaNormativa;

/// <summary>
/// Tramo 1 bis del MVP-1 de formatos (corte mínimo, confirmado 2026-08-14):
/// consulta el sumario diario del BOE y abre un <see cref="AvisoRevisionNormativa"/>
/// cuando el título de una publicación toca una norma de <see cref="NormasVigiladas"/>.
/// Sin interpretar nada — ni una IA ni una regla decide si la publicación
/// afecta de verdad al catálogo, eso lo hace una persona al revisar el
/// aviso. El sondeo y el catálogo son globales y el aviso se dirige a quien
/// mantiene el catálogo de formatos PRL. La réplica que obtiene el liderazgo
/// lo mantiene hasta publicar el resultado para cada Tenant propietario activo.
/// </summary>
public class VigilanciaNormativaBoeHostedService(
    IServiceScopeFactory ambitoFactory,
    IEleccionLiderService eleccionLider,
    ILogger<VigilanciaNormativaBoeHostedService> logger)
    : BackgroundService
{
    // El BOE publica de lunes a viernes; dos sondeos al día cubren con
    // margen el caso de que el sumario del día todavía no estuviera
    // publicado en el primer intento, sin necesidad de reintentos propios.
    private static readonly TimeSpan IntervaloSondeo = TimeSpan.FromHours(12);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // P41c: todo lo que haga este servicio de fondo lo hace la propia
        // plataforma, y la auditoría lo conserva como tal. Se declara aquí, en el
        // punto de entrada, y no alrededor de cada guardado: así ningún camino
        // interno —ni uno añadido después— se queda fuera por olvido.
        using var ambitoActor = AmbitoActorAuditoria.EstablecerSistema();

        using var temporizador = new PeriodicTimer(IntervaloSondeo);

        await EjecutarCicloAsync(stoppingToken);

        while (await temporizador.WaitForNextTickAsync(stoppingToken))
            await EjecutarCicloAsync(stoppingToken);
    }

    private async Task EjecutarCicloAsync(CancellationToken stoppingToken)
    {
        try
        {
            await eleccionLider.IntentarEjecutarComoLiderAsync(
                CatalogoAutomatizaciones.VigilanciaNormativaBoe, ProcesarYPublicarResultadoAsync, stoppingToken);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            // ASVS 4.0.3 V7.1.1: tipos, pila y SQLSTATE sin los mensajes de la excepción. El estado por Tenant
            // propietario lo registra cada ciclo de Tenant; aquí solo falla la coordinación o la publicación.
            logger.LogError(
                "Falló la coordinación o la publicación del estado de la vigilancia normativa del BOE. {Diagnostico}",
                DiagnosticoExcepcion.Describir(ex));
        }
    }

    private async Task ProcesarYPublicarResultadoAsync(CancellationToken stoppingToken)
    {
        int? publicacionesEvaluadas = null;
        string? codigoError = null;
        try
        {
            publicacionesEvaluadas = await ProcesarAsync(stoppingToken);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            codigoError = "fallo-procesamiento-boe";
            logger.LogError("Falló el procesamiento global del BOE ({TipoError}).", ex.GetType().Name);
        }

        await RegistrarEjecucionEnTodosLosTenantsAsync(
            codigoError is null, stoppingToken, publicacionesEvaluadas, codigoError);
    }

    /// <summary>
    /// Publica el resultado global del BOE para Automatizaciones en cada Tenant propietario activo.
    /// Si una escritura falla, el log identifica a ese Tenant propietario y el tipo de error.
    /// Los demás reciben el resultado del procesamiento global.
    /// </summary>
    private async Task RegistrarEjecucionEnTodosLosTenantsAsync(
        bool exitosa, CancellationToken stoppingToken, int? elementosEvaluados, string? codigoError)
    {
        List<Guid> tenantsActivos;
        using (var ambito = ambitoFactory.CreateScope())
        {
            tenantsActivos = await ambito.ServiceProvider.GetRequiredService<ITenantsQueryContext>()
                .Tenants.Where(t => t.Estado == EstadoTenant.Activo)
                .Select(t => t.Id)
                .ToListAsync(stoppingToken);
        }

        foreach (var tenantId in tenantsActivos)
        {
            stoppingToken.ThrowIfCancellationRequested();

            try
            {
                using var ambito = ambitoFactory.CreateScope();
                using var _ = AmbitoTenantExplicito.Establecer(tenantId);
                var registro = ambito.ServiceProvider.GetRequiredService<IRegistroAutomatizacionesService>();
                await registro.RegistrarEjecucionAsync(
                    CatalogoAutomatizaciones.VigilanciaNormativaBoe, exitosa, stoppingToken,
                    mensajeError: codigoError, elementosEvaluados: elementosEvaluados);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                logger.LogError(
                    "Falló el registro de la vigilancia normativa del BOE para el Tenant propietario {TenantId} ({TipoError}).",
                    tenantId, ex.GetType().Name);
            }
        }
    }

    /// <returns>Cuántas publicaciones traía el sumario del día.</returns>
    private async Task<int> ProcesarAsync(CancellationToken stoppingToken)
    {
        using var ambito = ambitoFactory.CreateScope();

        var cliente = ambito.ServiceProvider.GetRequiredService<IBoeSumarioClient>();
        var repositorio = ambito.ServiceProvider.GetRequiredService<IAvisoRevisionNormativaRepository>();
        var unitOfWork = ambito.ServiceProvider.GetRequiredService<IUnitOfWork>();

        var hoy = DiaDeNegocio.Hoy();
        var publicaciones = await cliente.ObtenerSumarioAsync(hoy, stoppingToken);
        if (publicaciones.Count == 0) return 0;

        var huboNuevos = false;

        foreach (var publicacion in publicaciones)
        {
            var normaCoincidente = NormasVigiladas.Detectar(publicacion.Titulo);
            if (normaCoincidente is null) continue;

            if (await repositorio.ExisteParaPublicacionAsync(publicacion.Identificador, stoppingToken)) continue;

            repositorio.Agregar(new AvisoRevisionNormativa(
                publicacion.Identificador, hoy, publicacion.Titulo, publicacion.UrlHtml,
                normaCoincidente, DateTime.UtcNow));
            huboNuevos = true;
        }

        if (huboNuevos)
        {
            // El aviso es del catálogo global y no tiene Tenant propietario, pero su registro de auditoría sí necesita uno:
            // el de plataforma, donde también queda la revisión de quien mantiene el catálogo. Solo decide dónde se audita,
            // no autoriza a nadie. Sin él, o con más de uno, el ciclo falla y se publica como fallo.
            var tenantDePlataforma = await ambito.ServiceProvider.GetRequiredService<ITenantsQueryContext>()
                .Tenants.Where(t => t.EsPlataforma)
                .Select(t => t.Id)
                .SingleAsync(stoppingToken);
            using (AmbitoTenantExplicito.Establecer(tenantDePlataforma))
                await unitOfWork.SaveChangesAsync(stoppingToken);
        }

        return publicaciones.Count;
    }
}
