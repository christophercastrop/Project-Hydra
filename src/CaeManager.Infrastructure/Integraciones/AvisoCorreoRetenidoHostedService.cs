using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using CaeManager.Application.Common;
using CaeManager.Application.Tenants;
using CaeManager.Domain.Common;
using CaeManager.Domain.Integraciones;
using CaeManager.Domain.Notificaciones;
using CaeManager.Domain.Tenants;
using CaeManager.Infrastructure.Coordinacion;
using CaeManager.Infrastructure.Identity;
using CaeManager.Infrastructure.Persistence;
using CaeManager.Infrastructure.Seguridad;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace CaeManager.Infrastructure.Integraciones;

/// <summary>
/// Avisa en la campana al Administrador del Tenant propietario cuando una conexión tiene algún <see cref="EventoWebhook"/>
/// <see cref="EstadoEventoWebhook.Retenido"/> recibido hace más de <see cref="RetencionEventosWebhookOptions.DiasRetencion"/>
/// días. Un evento Retenido no se borra ni se redacta por antigüedad: vuelve a la cola cuando su conexión se verifica y, si eso no llega, alguien tiene que mirarlo.
///
/// Es un servicio propio, y no parte de <see cref="RedaccionPayloadWebhookHostedService"/>, porque no depende de
/// <see cref="RetencionEventosWebhookOptions.Activa"/>: con la redacción apagada el aviso sale igual.
///
/// Destinatarios: los Administradores activos con cuenta en el propio Tenant propietario
/// (<see cref="VigilanciaInicioSesionService.AdministradoresAsync"/>). Ni el Operador CAE externo ni el Actor de Plataforma.
///
/// Un aviso por conexión y Administrador, siempre en la misma fila (<see cref="EventoAviso"/>). Cuándo se crea, se retira
/// y se reabre: <see cref="SincronizarAvisos"/>. A quien deja de ser destinatario se le elimina el aviso sin leer
/// (<see cref="SinLeerDeQuienYaNoEsDestinatario"/>). Un correo que se liberó y vuelve a quedar Retenido no reabre un aviso
/// ya leído.
///
/// Si no hay ningún destinatario, el ciclo lo registra como advertencia con el Tenant y el número de conexiones.
/// </summary>
public class AvisoCorreoRetenidoHostedService(
    IServiceScopeFactory ambitoFactory, IEleccionLiderService eleccionLider,
    IOptions<RetencionEventosWebhookOptions> opciones, ILogger<AvisoCorreoRetenidoHostedService> logger)
    : BackgroundService
{
    private static readonly TimeSpan IntervaloSondeo = TimeSpan.FromHours(24);

    /// <summary>Lo que hay fuera de plazo en una conexión.</summary>
    /// <param name="RetenidoDesdeUtc">Recepción del Retenido fuera de plazo más antiguo; <c>null</c>, no hay ninguno.</param>
    /// <param name="OtrosSinTerminar">Hay eventos igual de antiguos Pendientes o Procesando: uno liberado que aún no se ha resuelto.</param>
    internal sealed record SituacionConexion(
        Guid ConexionId, ProveedorIntegracion Proveedor, string Nombre, DateTime? RetenidoDesdeUtc, bool OtrosSinTerminar);

    /// <summary>El evento fuera de plazo más antiguo de una conexión en un estado.</summary>
    internal sealed record EventosFueraDePlazo(Guid ConexionId, EstadoEventoWebhook Estado, DateTime MasAntiguoUtc);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // P41c: lo que hace este servicio de fondo lo hace la propia plataforma, y así queda en la auditoría.
        using var ambitoActor = AmbitoActorAuditoria.EstablecerSistema();

        using var temporizador = new PeriodicTimer(IntervaloSondeo);

        await AvisarATodosLosTenantsAsync(stoppingToken);

        while (await temporizador.WaitForNextTickAsync(stoppingToken))
            await AvisarATodosLosTenantsAsync(stoppingToken);
    }

    private async Task AvisarATodosLosTenantsAsync(CancellationToken stoppingToken)
    {
        try
        {
            await eleccionLider.IntentarEjecutarComoLiderAsync("aviso-correo-retenido", ProcesarTodosLosTenantsAsync, stoppingToken);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            logger.LogError("Falló un ciclo del aviso de correo retenido. {Diagnostico}", DiagnosticoExcepcion.Describir(ex));
        }
    }

    private async Task ProcesarTodosLosTenantsAsync(CancellationToken stoppingToken)
    {
        List<Guid> tenantsActivos;
        using (var ambito = ambitoFactory.CreateScope())
        {
            tenantsActivos = await ambito.ServiceProvider.GetRequiredService<ITenantsQueryContext>()
                .Tenants.Where(t => t.Estado == EstadoTenant.Activo)
                .Select(t => t.Id)
                .ToListAsync(stoppingToken);
        }

        await ProcesarTenantsAsync(tenantsActivos, stoppingToken);
    }

    internal async Task ProcesarTenantsAsync(IEnumerable<Guid> tenantIds, CancellationToken stoppingToken)
    {
        foreach (var tenantId in tenantIds)
        {
            stoppingToken.ThrowIfCancellationRequested();

            // El fallo de un Tenant no deja sin ciclo a los siguientes.
            try
            {
                using var ambito = ambitoFactory.CreateScope();
                using var _ = AmbitoTenantExplicito.Establecer(tenantId);

                var sinDestinatario = await AvisarTenantAsync(
                    ambito.ServiceProvider.GetRequiredService<CaeManagerDbContext>(),
                    ambito.ServiceProvider.GetRequiredService<INotificacionUsuarioRepository>(),
                    tenantId, TimeSpan.FromDays(opciones.Value.DiasRetencion), stoppingToken);

                if (sinDestinatario > 0)
                    logger.LogWarning(
                        "El Tenant propietario {TenantId} tiene {Conexiones} conexiones con correo retenido fuera de plazo y ningún Administrador al que avisar.",
                        tenantId, sinDestinatario);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                logger.LogError(
                    "Falló el aviso de correo retenido del Tenant propietario {TenantId}; se continúa con el resto de Tenants en este ciclo. {Diagnostico}",
                    tenantId, DiagnosticoExcepcion.Describir(ex));
            }
        }
    }

    /// <summary>El ciclo de un Tenant, ya dentro de su <see cref="AmbitoTenantExplicito"/>.</summary>
    /// <returns>Cuántas conexiones tienen correo retenido fuera de plazo sin ningún Administrador al que avisar.</returns>
    internal static async Task<int> AvisarTenantAsync(
        CaeManagerDbContext db, INotificacionUsuarioRepository notificaciones, Guid tenantId, TimeSpan plazo, CancellationToken stoppingToken)
    {
        var conexiones = await db.ConexionesIntegracion
            .Select(c => new { c.Id, c.Proveedor, c.BuzonEmail, c.Nombre })
            .ToListAsync(stoppingToken);
        if (conexiones.Count == 0) return 0;

        // Se agrupa en la base: el payload no se lee.
        var fueraDePlazo = await SinTerminarFueraDePlazo(db.EventosWebhook, DateTime.UtcNow - plazo)
            .GroupBy(e => new { e.ConexionIntegracionId, e.Estado })
            .Select(g => new EventosFueraDePlazo(g.Key.ConexionIntegracionId, g.Key.Estado, g.Min(e => e.FechaRecepcionUtc)))
            .ToListAsync(stoppingToken);

        IReadOnlyCollection<Guid> administradores = fueraDePlazo.Any(e => e.Estado == EstadoEventoWebhook.Retenido)
            ? (await VigilanciaInicioSesionService.AdministradoresAsync(
                db, Roles.Administrador.ToUpperInvariant(), tenantId, usuarioId: null, stoppingToken)).Select(a => a.Id).ToHashSet()
            : [];
        var sinDestinatario = 0;

        foreach (var conexion in conexiones)
        {
            var nombre = conexion.Proveedor == ProveedorIntegracion.Microsoft365 ? conexion.BuzonEmail : conexion.Nombre;
            var situacion = Situacion(conexion.Id, conexion.Proveedor, nombre, fueraDePlazo);
            var existentes = await notificaciones.ObtenerPorEventoOrigenAsync(EventoAviso(conexion.Id), stoppingToken);

            foreach (var aviso in SincronizarAvisos(situacion, administradores, existentes, plazo))
                notificaciones.Agregar(aviso);
            db.NotificacionesUsuario.RemoveRange(SinLeerDeQuienYaNoEsDestinatario(situacion, administradores, existentes));

            if (situacion.RetenidoDesdeUtc is not null && administradores.Count == 0) sinDestinatario++;
        }

        await db.SaveChangesAsync(stoppingToken);
        return sinDestinatario;
    }

    /// <summary>
    /// Los eventos sin estado terminal recibidos antes de <paramref name="limiteUtc"/>, estrictamente: el mismo límite con
    /// el que se redactan los resueltos (<see cref="IEventoWebhookRepository.ObtenerParaRedactarAsync"/>).
    /// </summary>
    internal static IQueryable<EventoWebhook> SinTerminarFueraDePlazo(IQueryable<EventoWebhook> eventos, DateTime limiteUtc) =>
        eventos.Where(e => e.FechaRecepcionUtc < limiteUtc
            && e.Estado != EstadoEventoWebhook.Completado && e.Estado != EstadoEventoWebhook.DescartadoDefinitivo);

    internal static SituacionConexion Situacion(
        Guid conexionId, ProveedorIntegracion proveedor, string nombre, IReadOnlyCollection<EventosFueraDePlazo> fueraDePlazo) =>
        new(conexionId, proveedor, nombre,
            fueraDePlazo.FirstOrDefault(e => e.ConexionId == conexionId && e.Estado == EstadoEventoWebhook.Retenido)?.MasAntiguoUtc,
            fueraDePlazo.Any(e => e.ConexionId == conexionId && e.Estado != EstadoEventoWebhook.Retenido));

    /// <summary>
    /// Identifica el aviso de una conexión: el mismo en todas las vueltas, para que el índice único de
    /// <see cref="NotificacionUsuario"/> (Tenant, destinatario y evento) impida una segunda fila.
    /// </summary>
    internal static Guid EventoAviso(Guid conexionId) =>
        new(SHA256.HashData(Encoding.UTF8.GetBytes($"aviso-correo-retenido/{conexionId:N}")).AsSpan(0, 16));

    /// <summary>
    /// Deja los avisos de una conexión al día:
    /// <list type="bullet">
    /// <item>Con Retenidos fuera de plazo: se crea el que falta y el que sigue sin leer solo actualiza su texto.</item>
    /// <item>Leído y con el mismo correo retenido: no se reabre. Se reabre si el más antiguo cumplió el plazo después de
    /// que se presentase el aviso (<see cref="NotificacionUsuario.CreadaEnUtc"/>): lo que motivó aquel aviso ya se resolvió
    /// y esto es una retención posterior. Los correos que van cumpliendo el plazo detrás del más antiguo no lo reabren.</item>
    /// <item>Sin nada fuera de plazo: el aviso sin leer se retira y conserva su fila.
    /// Si el correo se liberó pero aún no ha terminado de procesarse, se deja como está: puede volver a quedar Retenido, y
    /// retirado ya no se reabriría.</item>
    /// </list>
    /// </summary>
    /// <param name="existentes">Los avisos de esta conexión, ya acotados al Tenant.</param>
    /// <returns>Los avisos que no existían, por añadir.</returns>
    internal static IReadOnlyList<NotificacionUsuario> SincronizarAvisos(
        SituacionConexion situacion, IReadOnlyCollection<Guid> administradores,
        IReadOnlyCollection<NotificacionUsuario> existentes, TimeSpan plazo)
    {
        if (situacion.RetenidoDesdeUtc is not { } desdeUtc)
        {
            if (!situacion.OtrosSinTerminar)
                foreach (var aviso in existentes.Where(n => !n.Leida))
                    aviso.MarcarComoLeida();
            return [];
        }

        var mensaje = MensajeDelAviso(situacion.Proveedor, situacion.Nombre, desdeUtc);
        var porDestinatario = existentes.ToDictionary(n => n.UsuarioDestinatarioId);
        var nuevas = new List<NotificacionUsuario>();

        foreach (var administrador in administradores)
        {
            if (!porDestinatario.TryGetValue(administrador, out var existente))
                nuevas.Add(new NotificacionUsuario(
                    administrador, "Mensajes retenidos sin procesar", mensaje, "/integraciones", "Ver Conexiones", EventoAviso(situacion.ConexionId)));
            else if (!existente.Leida)
                existente.ActualizarMensaje(mensaje);
            else if (desdeUtc + plazo > existente.CreadaEnUtc)
                existente.Reabrir(mensaje);
        }

        return nuevas;
    }

    /// <summary>
    /// Los avisos sin leer de quien ya no es Administrador activo, mientras haya correo retenido fuera de plazo. Se eliminan
    /// en vez de darse por leídos: si recupera el rol con el mismo correo aún retenido, el aviso se le crea de nuevo. El que
    /// leyó conserva su fila y no se repite.
    /// </summary>
    internal static IReadOnlyList<NotificacionUsuario> SinLeerDeQuienYaNoEsDestinatario(
        SituacionConexion situacion, IReadOnlyCollection<Guid> administradores, IReadOnlyCollection<NotificacionUsuario> existentes) =>
        situacion.RetenidoDesdeUtc is null
            ? []
            : [.. existentes.Where(n => !n.Leida && !administradores.Contains(n.UsuarioDestinatarioId))];

    /// <summary>Solo la conexión, desde cuándo y qué hacer: nada del contenido ni del remitente.</summary>
    private static string MensajeDelAviso(ProveedorIntegracion proveedor, string nombre, DateTime desdeUtc)
    {
        var conexion = proveedor == ProveedorIntegracion.Microsoft365 ? "El buzón" : "La línea";
        var desde = desdeUtc.EnHoraPeninsular().ToString("dd/MM/yyyy", CultureInfo.InvariantCulture);
        return $"{conexion} {nombre} tiene mensajes retenidos sin procesar desde el {desde}. No se borran por antigüedad. "
            + "Revisa su estado en Conexiones.";
    }
}
