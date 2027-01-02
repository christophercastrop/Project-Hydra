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
/// Sale a las 7:00 de Madrid, todos los días; si la aplicación estaba parada a esa hora, al
/// arrancar ese mismo día (decisión de producto, 2026-12-24). Nunca antes de las 7:00.
///
/// Lo que falla se reintenta a los 15, 30 y 60 minutos (<see cref="EsperasDeReintento"/>), solo
/// mientras siga siendo el mismo día de Madrid y solo a quien no lo recibió. Que no haya
/// destinatarios no se reintenta: lo arregla una persona, no el tiempo.
///
/// Envuelto en elección de líder (P3-30), igual que
/// <see cref="Integraciones.RenovacionSuscripcionWebhookHostedService"/>, también en los
/// reintentos. El liderazgo serializa los ciclos; el registro de una ejecución correcta
/// evita repetir el resumen en el mismo día de negocio tras reiniciar.
///
/// Destinatarios: cuentas activas de Administrador y Dirección CAE del Tenant propietario
/// o de un Operador CAE externo que cumpla el mismo criterio que para Visitas urgentes.
/// La elegibilidad y la dirección se comprueban de nuevo antes de cada envío.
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
    TimeProvider reloj,
    ILogger<EnvioAlertasVencimientoHostedService> logger)
    : BackgroundService
{
    /// <summary>Espera antes de cada reintento del mismo día. Agotadas, el resumen no se vuelve a intentar hasta el día siguiente.</summary>
    internal static readonly IReadOnlyList<TimeSpan> EsperasDeReintento =
        [TimeSpan.FromMinutes(15), TimeSpan.FromMinutes(30), TimeSpan.FromMinutes(60)];

    /// <summary>Espera máxima entre dos comprobaciones: una sola espera de un día no notaría un ajuste del reloj del servidor.</summary>
    internal static readonly TimeSpan IntervaloMaximo = TimeSpan.FromHours(1);

    private static readonly TimeSpan EsperaMinima = TimeSpan.FromSeconds(1);

    private readonly record struct Intento(int Fallos, DateTimeOffset NoAntesDe)
    {
        public static readonly Intento NingunoHoy = new(0, DateTimeOffset.MaxValue);
    }

    // La memoria solo programa las esperas. Cada reserva se confirma antes de llamar al proveedor.
    private DateOnly _dia;
    private Intento _cicloCompleto;
    private readonly Dictionary<Guid, Intento> _porTenant = [];

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // P41c: todo lo que haga este servicio de fondo lo hace la propia
        // plataforma, y la auditoría lo conserva como tal. Se declara aquí, en el
        // punto de entrada, y no alrededor de cada guardado: así ningún camino
        // interno —ni uno añadido después— se queda fuera por olvido.
        using var ambitoActor = AmbitoActorAuditoria.EstablecerSistema();

        while (!stoppingToken.IsCancellationRequested)
        {
            await EnviarLoQueTocaAsync(stoppingToken);
            try
            {
                await Task.Delay(EsperaHastaLaSiguienteComprobacion(), reloj, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
        }
    }

    /// <summary>El ciclo completo del día si ya son las 7:00 de Madrid, o los reintentos vencidos. Interno para probarlo sin esperar.</summary>
    internal async Task EnviarLoQueTocaAsync(CancellationToken stoppingToken)
    {
        var ahora = reloj.GetUtcNow();
        var hoy = DiaDeNegocio.De(ahora);
        if (hoy != _dia)
        {
            _dia = hoy;
            _cicloCompleto = new(0, HoraDeEnvio(hoy));
            _porTenant.Clear();
        }

        var completo = _cicloCompleto.NoAntesDe <= ahora;
        if (!completo && !_porTenant.Values.Any(i => i.NoAntesDe <= ahora))
            return;

        var terminado = false;
        try
        {
            // Si otra instancia tiene el liderazgo, está enviando ella: se vuelve a mirar más tarde por si no termina.
            terminado = await eleccionLider.IntentarEjecutarComoLiderAsync(
                "envio-alertas-vencimiento", ct => ProcesarTenantsAsync(completo, ahora, ct), stoppingToken);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            return;
        }
        catch (Exception ex)
        {
            // ASVS 4.0.3 V7.1.1: se registran tipos, pila y SQLSTATE sin los mensajes de la excepción.
            logger.LogError("Falló un ciclo de envío del resumen de alertas de vencimiento por correo. {Diagnostico}",
                DiagnosticoExcepcion.Describir(ex));
        }

        if (completo)
            _cicloCompleto = terminado ? Intento.NingunoHoy : SiguienteTrasFallo(_cicloCompleto);

        // Los reintentos a los que no se llegó en este paso no pueden quedar vencidos: se repetirían sin espera.
        foreach (var (tenantId, intento) in _porTenant.Where(p => p.Value.NoAntesDe <= ahora).ToList())
            _porTenant[tenantId] = SiguienteTrasFallo(intento);
    }

    /// <summary>Hasta las próximas 7:00 de Madrid o el primer reintento, y como mucho <see cref="IntervaloMaximo"/>.</summary>
    internal TimeSpan EsperaHastaLaSiguienteComprobacion()
    {
        var ahora = reloj.GetUtcNow();
        var siguiente = _porTenant.Values.Append(_cicloCompleto).Select(i => i.NoAntesDe)
            .Append(HoraDeEnvio(DiaDeNegocio.De(ahora).AddDays(1))).Min();
        var espera = siguiente - ahora;
        return espera < EsperaMinima ? EsperaMinima : espera > IntervaloMaximo ? IntervaloMaximo : espera;
    }

    private static DateTimeOffset HoraDeEnvio(DateOnly dia) =>
        new(DiaDeNegocio.EnUtc(dia, CatalogoAutomatizaciones.HoraResumenVencimientos));

    private Intento SiguienteTrasFallo(Intento intento) => intento.Fallos < EsperasDeReintento.Count
        ? new(intento.Fallos + 1, reloj.GetUtcNow() + EsperasDeReintento[intento.Fallos])
        : Intento.NingunoHoy;

    // protected virtual para poder ejercitar el bucle por Tenant (y su registro de fallos) sin base de datos.
    protected virtual async Task<List<Guid>> ObtenerTenantsActivosAsync(CancellationToken stoppingToken)
    {
        using var ambito = ambitoFactory.CreateScope();
        return await ambito.ServiceProvider.GetRequiredService<ITenantsQueryContext>()
            .Tenants.Where(t => t.Estado == EstadoTenant.Activo)
            .Select(t => t.Id)
            .ToListAsync(stoppingToken);
    }

    private async Task ProcesarTenantsAsync(bool completo, DateTimeOffset ahora, CancellationToken stoppingToken)
    {
        var tenantsActivos = await ObtenerTenantsActivosAsync(stoppingToken);

        foreach (var tenantId in tenantsActivos)
        {
            stoppingToken.ThrowIfCancellationRequested();

            // Un Tenant ya tratado hoy sigue sus propios plazos, también si se repite el ciclo completo.
            var tratado = _porTenant.TryGetValue(tenantId, out var intento);
            if (tratado ? intento.NoAntesDe > ahora : !completo)
                continue;

            // Un fallo imprevisto al procesar o registrar el resultado de un Tenant
            // no impide enviar el resumen a los siguientes.
            var reintentar = true;
            try
            {
                reintentar = await ProcesarTenantAsync(tenantId, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                RegistrarFalloDeTenant(tenantId, ex);
            }

            _porTenant[tenantId] = reintentar ? SiguienteTrasFallo(intento) : Intento.NingunoHoy;
        }
    }

    // ASVS 4.0.3 V7.1.1: tipos, pila y SQLSTATE sin los mensajes de la excepción (pueden citar la dirección de un destinatario).
    private void RegistrarFalloDeTenant(Guid tenantId, Exception ex, Guid? correlacion = null) =>
        logger.LogError(
            "Falló el envío del resumen de alertas de vencimiento del tenant {TenantId} (correlación {Correlacion:N}). Se continúa con el resto de tenants en este ciclo. {Diagnostico}",
            tenantId, correlacion, DiagnosticoExcepcion.Describir(ex));

    /// <returns>Si el envío falló de un modo que se puede arreglar reintentando.</returns>
    private async Task<bool> ProcesarTenantAsync(Guid tenantId, CancellationToken stoppingToken)
    {
        using var ambito = ambitoFactory.CreateScope();
        using var _ = AmbitoTenantExplicito.Establecer(tenantId);

        var registroAutomatizaciones = ambito.ServiceProvider.GetRequiredService<IRegistroAutomatizacionesService>();
        if (!await registroAutomatizaciones.EstaActivoAsync(CatalogoAutomatizaciones.AlertasVencimientoDiarias, stoppingToken))
            return false;

        var estado = await ambito.ServiceProvider.GetRequiredService<IEstadoAutomatizacionRepository>()
            .ObtenerPorTrabajoAsync(CatalogoAutomatizaciones.AlertasVencimientoDiarias, stoppingToken);
        var ahora = reloj.GetUtcNow();
        var hoy = DiaDeNegocio.De(ahora);
        var horaDeEnvio = HoraDeEnvio(hoy);
        // Antes de la hora programada, un reinicio respeta lo ya hecho desde la medianoche de Madrid.
        // Al abrir el ciclo de hoy, un cierre tardío del ciclo anterior no debe saltarse el nuevo resumen.
        var inicio = ahora < horaDeEnvio ? DiaDeNegocio.InicioEnUtc(hoy) : horaDeEnvio.UtcDateTime;
        if (estado?.UltimoResultadoExitoso == true
            && estado.UltimaEjecucionUtc is { } ultimaEjecucion
            && ultimaEjecucion >= inicio && ultimaEjecucion <= ahora.UtcDateTime)
            return false;

        (string? MensajeError, int AlertasEvaluadas) resultado;
        try
        {
            resultado = await EjecutarEnvioAsync(ambito, tenantId, stoppingToken);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            var correlacion = Guid.NewGuid();
            RegistrarFalloDeTenant(tenantId, ex, correlacion);
            await registroAutomatizaciones.RegistrarEjecucionAsync(
                CatalogoAutomatizaciones.AlertasVencimientoDiarias, exitosa: false, stoppingToken,
                mensajeError: DetalleFalloResumenVencimientos.DeCiclo(correlacion));
            return true;
        }

        await registroAutomatizaciones.RegistrarEjecucionAsync(
            CatalogoAutomatizaciones.AlertasVencimientoDiarias, exitosa: resultado.MensajeError is null, stoppingToken,
            mensajeError: resultado.MensajeError, elementosEvaluados: resultado.AlertasEvaluadas);
        return resultado.MensajeError is not (null or DetalleFalloResumenVencimientos.CodigoSinDestinatarios);
    }

    /// <returns>El detalle seguro del fallo, si lo hubo, y cuántas alertas se evaluaron.</returns>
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
        var emailService = ambito.ServiceProvider.GetRequiredService<IEmailService>();
        var (asunto, cuerpo) = ConstruirCorreo(alertas, opciones.Value.UrlBase);

        var mensajeError = await EnviarResumenAsync(emailService, directorio, asunto, cuerpo, tenantId, stoppingToken, new RegistroResumen(dbContext));
        return (mensajeError, alertas.Count);
    }

    internal Task<string?> EnviarResumenAsync(
        IEmailService emailService, DirectorioUsuariosTenant directorio,
        string asunto, string cuerpo, Guid tenantId, CancellationToken stoppingToken, IRegistroResumen registro) =>
        EnviarCorreosAsync(emailService, directorio.ObtenerCorreosParaResumenVencimientosAsync(stoppingToken),
            asunto, cuerpo, tenantId, stoppingToken, registro);

    /// <returns>El detalle seguro para Automatizaciones si falló algún envío o no hubo destinatarios.</returns>
    internal async Task<string?> EnviarCorreosAsync(
        IEmailService emailService, IAsyncEnumerable<string> destinatarios,
        string asunto, string cuerpo, Guid tenantId, CancellationToken stoppingToken, IRegistroResumen registro)
    {
        var correlacion = Guid.NewGuid();
        var fallos = 0;
        var huboDestinatarios = false;
        var dia = _dia == default ? DiaDeNegocio.Hoy(reloj) : _dia;
        await foreach (var correo in destinatarios.WithCancellation(stoppingToken))
        {
            huboDestinatarios = true;
            if (DiaDeNegocio.Hoy(reloj) != dia)
                return DetalleFalloResumenVencimientos.DeCiclo(correlacion);
            var huella = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
                System.Text.Encoding.UTF8.GetBytes($"{tenantId:N}:{correo.Trim().ToUpperInvariant()}")));
            var reserva = await registro.ReservarAsync(tenantId, dia, huella, stoppingToken);
            if (reserva == EstadoReserva.Confirmada) continue;
            if (reserva == EstadoReserva.Incierta)
            {
                fallos++;
                continue;
            }
            // La reserva puede haber esperado hasta el día siguiente. Todavía no ha salido el correo.
            if (DiaDeNegocio.Hoy(reloj) != dia)
            {
                await registro.FinalizarAsync(tenantId, dia, huella, false, stoppingToken);
                return DetalleFalloResumenVencimientos.DeCiclo(correlacion);
            }
            var resultado = await emailService.EnviarAsync(
                correo, asunto, cuerpo, TipoAvisoCorreo.Informativo,
                cancellationToken: stoppingToken);
            if (resultado.EsFallido)
            {
                fallos++;
                if (FalloCorreoSinEnvio.Acreditado(resultado.Error.Codigo))
                    await registro.FinalizarAsync(tenantId, dia, huella, false, stoppingToken);
                // El código de IEmailService clasifica el fallo. El mensaje puede contener datos personales.
                logger.LogWarning(
                    "Falló un envío del resumen de alertas de vencimiento (tenant {TenantId}, código {Codigo}, correlación {Correlacion:N}).",
                    tenantId, resultado.Error.Codigo, correlacion);
            }
            else
                await registro.FinalizarAsync(tenantId, dia, huella, true, stoppingToken);
        }

        if (!huboDestinatarios)
            return DetalleFalloResumenVencimientos.CodigoSinDestinatarios;

        return fallos == 0 ? null : DetalleFalloResumenVencimientos.DeEnvios(correlacion, fallos);
    }

    // internal para poder probar la normalización de la URL base sin levantar el servicio (InternalsVisibleTo de Web.Tests).
    internal static (string Asunto, string CuerpoHtml) ConstruirCorreo(IReadOnlyList<AlertaDto> alertas, string? urlBase)
    {
        var vencidos = alertas.Count(a => a.Estado == EstadoDocumento.Vencido);
        var mensuales = alertas.Count(a => a.Estado == EstadoDocumento.EnToleranciaMensual);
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
                <li><strong>{mensuales}</strong> documento(s) mensual(es) en tolerancia</li>
                <li><strong>{urgentes}</strong> documento(s) por vencer (urgente)</li>
                <li><strong>{proximos}</strong> documento(s) por vencer</li>
                <li><strong>{faltantes}</strong> documento(s) obligatorio(s) sin subir</li>
            </ul>
            {enlace}
            """;

        return (asunto, cuerpo);
    }
}
