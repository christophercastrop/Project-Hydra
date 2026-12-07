using CaeManager.Application.Alertas;
using CaeManager.Application.Alertas.Queries.ObtenerAlertas;
using CaeManager.Application.Asignaciones;
using CaeManager.Application.Common;
using CaeManager.Application.Tenants;
using CaeManager.Application.Configuracion;
using CaeManager.Domain.Common;
using CaeManager.Domain.Configuracion;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Tenants;
using CaeManager.Infrastructure.Autorizacion;
using CaeManager.Infrastructure.Configuracion;
using CaeManager.Infrastructure.Coordinacion;
using CaeManager.Infrastructure.Identity;
using CaeManager.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace CaeManager.Infrastructure.Alertas;

/// <summary>
/// Resumen diario por correo de las alertas de vencimiento (Issue #2) — el
/// valor real detrás del email de bienvenida, según el propio Issue: "el
/// valor real de negocio está en alertas proactivas de vencimiento de
/// Documentos por correo, no solo el email de bienvenida".
///
/// Envuelto en elección de líder (P3-30), igual que
/// <see cref="Integraciones.RenovacionSuscripcionWebhookHostedService"/> —
/// El liderazgo serializa los ciclos; el registro de una ejecución correcta
/// evita repetir el resumen en el mismo día de negocio tras reiniciar.
///
/// Destinatarios: Administrador y DireccionCae del tenant — roles con
/// visión total ya establecida (<c>RolesDeAdministracionAmpliada</c>), no
/// una cartera por Gestor CAE. Atribuir una alerta a "el" Gestor responsable
/// exigiría resolver Trabajador → Empresa/Subcontrata → Cliente, y una
/// Empresa/Subcontrata puede prestar servicio a varios Clientes a la vez
/// (EmpresaCliente/SubcontrataCliente son N:M, ver Fase 31) — un Documento
/// compartido no tiene un único "responsable de cartera" sin una decisión de
/// producto que no se ha tomado todavía. Acotado a los roles globales por
/// ahora; el resumen por Gestor CAE queda en Project-Hydra-Negocio/tecnico/ROADMAP.md como extensión futura.
///
/// Cálculo de alertas reutilizado de <see cref="ObtenerAlertasQueryHandler.CalcularAsync"/>
/// sin pasar por <see cref="IAlcanceDatosService"/> (que depende del usuario
/// de la sesión actual, inexistente en un job de fondo) — <c>null, null</c>
/// pide el cálculo sin restricción de cartera dentro del tenant ya acotado
/// por <see cref="AmbitoTenantExplicito"/>.
/// </summary>
public class EnvioAlertasVencimientoHostedService(
    IServiceScopeFactory ambitoFactory,
    IEleccionLiderService eleccionLider,
    IOptions<AlertasPorCorreoOptions> opciones,
    ILogger<EnvioAlertasVencimientoHostedService> logger)
    : BackgroundService
{
    private static readonly TimeSpan IntervaloSondeo = TimeSpan.FromHours(24);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // P41c: todo lo que haga este servicio de fondo lo hace la propia
        // plataforma, y la auditoría lo conserva como tal. Se declara aquí, en el
        // punto de entrada, y no alrededor de cada guardado: así ningún camino
        // interno —ni uno añadido después— se queda fuera por olvido.
        using var ambitoActor = AmbitoActorAuditoria.EstablecerSistema();

        using var temporizador = new PeriodicTimer(IntervaloSondeo);

        await EnviarATodosLosTenantsAsync(stoppingToken);

        while (await temporizador.WaitForNextTickAsync(stoppingToken))
            await EnviarATodosLosTenantsAsync(stoppingToken);
    }

    private async Task EnviarATodosLosTenantsAsync(CancellationToken stoppingToken)
    {
        try
        {
            await eleccionLider.IntentarEjecutarComoLiderAsync("envio-alertas-vencimiento", ProcesarTodosLosTenantsAsync, stoppingToken);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            // ASVS 4.0.3 V7.1.1: sin la excepción entera. El mensaje de una excepción de envío
            // (o de acceso a datos) puede citar la dirección de un destinatario; se registra solo el tipo.
            logger.LogError("Falló un ciclo de envío del resumen de alertas de vencimiento por correo ({TipoExcepcion}).",
                ex.GetType().Name);
        }
    }

    // protected virtual para poder ejercitar el bucle por Tenant (y su registro de fallos) sin base de datos.
    protected virtual async Task<List<Guid>> ObtenerTenantsActivosAsync(CancellationToken stoppingToken)
    {
        using var ambito = ambitoFactory.CreateScope();
        return await ambito.ServiceProvider.GetRequiredService<ITenantsQueryContext>()
            .Tenants.Where(t => t.Estado == EstadoTenant.Activo)
            .Select(t => t.Id)
            .ToListAsync(stoppingToken);
    }

    private async Task ProcesarTodosLosTenantsAsync(CancellationToken stoppingToken)
    {
        var tenantsActivos = await ObtenerTenantsActivosAsync(stoppingToken);

        foreach (var tenantId in tenantsActivos)
        {
            stoppingToken.ThrowIfCancellationRequested();

            // Aislado igual que ProcesadorAnalisisDocumentoHostedService: sin
            // este try/catch, un tenant sin destinatarios válidos o con un
            // fallo persistente de IEmailService abortaba este foreach
            // entero y dejaba sin resumen diario a los tenants siguientes.
            try
            {
                await ProcesarTenantAsync(tenantId, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                RegistrarFalloDeTenant(tenantId, ex);
            }
        }
    }

    // ASVS 4.0.3 V7.1.1: sin la excepción entera (su mensaje puede citar la dirección de un destinatario).
    private void RegistrarFalloDeTenant(Guid tenantId, Exception ex) =>
        logger.LogError(
            "Falló el envío del resumen de alertas de vencimiento del tenant {TenantId} ({TipoExcepcion}); se continúa con el resto de tenants en este ciclo.",
            tenantId, ex.GetType().Name);

    private async Task ProcesarTenantAsync(Guid tenantId, CancellationToken stoppingToken)
    {
        using var ambito = ambitoFactory.CreateScope();
        using var _ = AmbitoTenantExplicito.Establecer(tenantId);

        var registroAutomatizaciones = ambito.ServiceProvider.GetRequiredService<IRegistroAutomatizacionesService>();
        if (!await registroAutomatizaciones.EstaActivoAsync(CatalogoAutomatizaciones.AlertasVencimientoDiarias, stoppingToken))
            return;

        var estado = await ambito.ServiceProvider.GetRequiredService<IEstadoAutomatizacionRepository>()
            .ObtenerPorTrabajoAsync(CatalogoAutomatizaciones.AlertasVencimientoDiarias, stoppingToken);
        if (estado?.UltimoResultadoExitoso == true
            && estado.UltimaEjecucionUtc is { } ultimaEjecucion
            && DiaDeNegocio.De(new DateTimeOffset(DateTime.SpecifyKind(ultimaEjecucion, DateTimeKind.Utc))) == DiaDeNegocio.Hoy())
            return;

        try
        {
            // Éxito solo si TODOS los destinatarios recibieron el resumen —
            // antes, un fallo de envío individual solo dejaba un warning en
            // el log y el ciclo se registraba "exitosa" igual, ocultando el
            // fallo en la pantalla de Automatizaciones.
            var (mensajeError, alertasEvaluadas) = await EjecutarEnvioAsync(ambito, tenantId, stoppingToken);
            await registroAutomatizaciones.RegistrarEjecucionAsync(
                CatalogoAutomatizaciones.AlertasVencimientoDiarias, exitosa: mensajeError is null, stoppingToken,
                mensajeError: mensajeError, elementosEvaluados: alertasEvaluadas);
        }
        catch
        {
            await registroAutomatizaciones.RegistrarEjecucionAsync(
                CatalogoAutomatizaciones.AlertasVencimientoDiarias, exitosa: false, stoppingToken,
                mensajeError: "No se pudo completar el envío del resumen de vencimientos.");
            throw;
        }
    }

    /// <returns>El mensaje de error si al menos un destinatario no recibió el correo (null si todos lo recibieron), y cuántas alertas se evaluaron.</returns>
    protected virtual async Task<(string? MensajeError, int AlertasEvaluadas)> EjecutarEnvioAsync(IServiceScope ambito, Guid tenantId, CancellationToken stoppingToken)
    {
        var dbContext = ambito.ServiceProvider.GetRequiredService<CaeManagerDbContext>();
        var alcanceDatos = ambito.ServiceProvider.GetRequiredService<IAlcanceDatosService>();
        var documentosFaltantesService = ambito.ServiceProvider.GetRequiredService<IDocumentosFaltantesService>();
        var resolverClientePrincipal = ambito.ServiceProvider.GetRequiredService<IResolverClientePrincipalService>();
        // Instanciado directo, sin pasar por MediatR: CalcularAsync es el
        // punto de entrada explícito pensado exactamente para esto (ver su
        // comentario) — MediatR no garantiza que el tipo concreto del
        // handler sea resoluble por sí mismo desde el contenedor.
        var handler = new ObtenerAlertasQueryHandler(
            dbContext, dbContext, dbContext, dbContext, dbContext, dbContext, dbContext, resolverClientePrincipal, alcanceDatos, documentosFaltantesService, dbContext, dbContext);

        var alertas = await handler.CalcularAsync(trabajadorIdsVisibles: null, centroIdsVisibles: null, empresaIdsVisibles: null, stoppingToken);
        if (alertas.Count == 0) return (null, 0);

        var directorio = ambito.ServiceProvider.GetRequiredService<DirectorioUsuariosTenant>();
        var administradores = await directorio.ObtenerVisiblesEnRolAsync(Roles.Administrador, stoppingToken);
        var direccionCae = await directorio.ObtenerVisiblesEnRolAsync(Roles.DireccionCae, stoppingToken);

        var destinatarios = administradores.Concat(direccionCae)
            .Where(u => !string.IsNullOrWhiteSpace(u.Email))
            .DistinctBy(u => u.Id)
            .ToList();

        if (destinatarios.Count == 0) return (null, alertas.Count);

        var emailService = ambito.ServiceProvider.GetRequiredService<IEmailService>();
        var (asunto, cuerpo) = ConstruirCorreo(alertas, opciones.Value.UrlBase);

        // REC-126: si falla algún envío, el estado muestra un texto fijo de producto.
        var mensajeError = await EnviarResumenAsync(emailService, destinatarios, asunto, cuerpo, tenantId, stoppingToken);
        return (mensajeError, alertas.Count);
    }

    /// <returns>Un texto fijo para el estado de la automatización, o null si todos recibieron el resumen.</returns>
    internal async Task<string?> EnviarResumenAsync(
        IEmailService emailService, IReadOnlyList<CuentaVisibleEnRol> destinatarios,
        string asunto, string cuerpo, Guid tenantId, CancellationToken stoppingToken)
    {
        string? mensajeError = null;
        foreach (var destinatario in destinatarios)
        {
            var resultado = await emailService.EnviarAsync(
                destinatario.Email!, asunto, cuerpo, TipoAvisoCorreo.Informativo,
                cancellationToken: stoppingToken);
            if (resultado.EsFallido)
            {
                mensajeError = "No se pudo enviar el resumen de vencimientos a todos los destinatarios.";
                // ASVS 4.0.3 V7.1.1: ni la dirección ni el mensaje del error (que un IEmailService puede
                // componer con ella) van al registro; el código basta para clasificar el fallo.
                logger.LogWarning(
                    "No se pudo enviar el resumen de alertas de vencimiento a un destinatario (tenant {TenantId}, código {Codigo}).",
                    tenantId, resultado.Error.Codigo);
            }
        }

        return mensajeError;
    }

    // internal para poder probar la normalización de la URL base sin levantar el servicio (InternalsVisibleTo de Web.Tests).
    internal static (string Asunto, string CuerpoHtml) ConstruirCorreo(IReadOnlyList<AlertaDto> alertas, string? urlBase)
    {
        var vencidos = alertas.Count(a => a.Estado == EstadoDocumento.Vencido);
        var urgentes = alertas.Count(a => a.Estado == EstadoDocumento.Urgente);
        var proximos = alertas.Count(a => a.Estado == EstadoDocumento.Proximo);
        var faltantes = alertas.Count(a => a.Estado == EstadoDocumento.Faltante);

        var asunto = $"{Marca.Nombre} — {alertas.Count} alerta(s) de documentación pendientes de revisión";

        // AlertasPorCorreo:UrlBase no tiene validador de arranque: una URL que no sea absoluta http(s) se trata
        // como «sin configurar» (resumen sin enlace) en vez de impedir el resumen del Tenant.
        var enlace = !Uri.TryCreate(urlBase?.Trim(), UriKind.Absolute, out var destino)
                     || (destino.Scheme != Uri.UriSchemeHttps && destino.Scheme != Uri.UriSchemeHttp)
            ? string.Empty
            : BotonCorreo.Html("Ver el detalle en Alertas", $"{destino.AbsoluteUri.TrimEnd('/')}/alertas");

        var cuerpo = $"""
            <p>Resumen diario de documentación pendiente en {Marca.Nombre}:</p>
            <ul>
                <li><strong>{vencidos}</strong> documento(s) vencido(s)</li>
                <li><strong>{urgentes}</strong> próximo(s) a vencer (urgente)</li>
                <li><strong>{proximos}</strong> próximo(s) a vencer</li>
                <li><strong>{faltantes}</strong> documento(s) obligatorio(s) sin subir</li>
            </ul>
            {enlace}
            """;

        return (asunto, cuerpo);
    }
}
