using CaeManager.Application.Common;
using CaeManager.Domain.Comunicaciones;
using CaeManager.Domain.Notificaciones;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace CaeManager.Application.Comunicaciones.Deteccion;

public class AlertasCriticasOptions
{
    public const string Seccion = "AlertasCriticas";
    /// <summary>Clave: Tenant propietario del buzón, que es el Operador CAE. Una lista vacía desactiva las reglas de ese Tenant.</summary>
    public Dictionary<Guid, string[]> ExpresionesPorOperadorCae { get; set; } = [];
}

public record SegundaOpinionCritica(bool EsCritica, int Confianza);

public interface ISegundaOpinionCriticaIa
{
    Task<SegundaOpinionCritica?> EvaluarAsync(string texto, CancellationToken cancellationToken);
}

public interface IAlertaCriticaRepository
{
    /// <summary>La alerta Pendiente de la conversación (como mucho una: índice único parcial), incluida la recién añadida en esta unidad de trabajo.</summary>
    Task<AlertaCriticaConversacion?> ObtenerPendientePorConversacionAsync(Guid conversacionId, CancellationToken cancellationToken);
    /// <summary>La que muestra la conversación: la Pendiente si la hay; si no, la más reciente ya resuelta.</summary>
    Task<AlertaCriticaConversacion?> ObtenerVigentePorConversacionAsync(Guid conversacionId, CancellationToken cancellationToken);
    /// <summary>Los cuerpos de los mensajes del hilo cuya alerta ya se descartó o se confirmó.</summary>
    Task<IReadOnlyList<string>> ObtenerCuerposResueltosAsync(Guid conversacionId, Guid mensajeActualId, CancellationToken cancellationToken);
    Task<AlertaCriticaConversacion?> ObtenerPorIdAsync(Guid id, CancellationToken cancellationToken);
    void Agregar(AlertaCriticaConversacion alerta);
}

/// <summary>
/// De unos Coordinadores CAE del Tenant activo, los que ven la conversación con su Asignación de Cartera o la de su equipo.
/// Aplica a cada uno la regla de la bandeja (<c>ConversacionVisibleAsync</c>), no el alcance de la sesión que actúa.
/// </summary>
public interface ICoordinadoresQueVenConversacion
{
    Task<IReadOnlyList<Guid>> FiltrarAsync(
        Guid conversacionId, IReadOnlyCollection<Guid> coordinadores, CancellationToken cancellationToken);
}

public interface IAlertaCriticaService
{
    Task ProcesarAsync(Mensaje mensaje, CancellationToken cancellationToken);
}

/// <summary>Se incorpora a la misma unidad de trabajo de la ingesta. Solo propone; no confirma ni envía correo.</summary>
public class AlertaCriticaService(
    IAlertaCriticaRepository repositorio,
    INotificacionUsuarioRepository notificaciones,
    IDirectorioUsuariosService directorio,
    ICoordinadoresQueVenConversacion coordinadoresQueVen,
    ITenantActual tenantActual,
    IOptionsMonitor<AlertasCriticasOptions> opciones,
    ISegundaOpinionCriticaIa segundaOpinion,
    CaeManager.Application.Cumplimiento.IInstruccionTratamientoIaService instruccionTratamientoIa,
    ILogger<AlertaCriticaService> logger) : IAlertaCriticaService
{
    // Nunca rompe la ingesta: un fallo del detector, del directorio o del repositorio se registra con un diagnóstico sin texto libre.
    // La ingesta del mensaje continúa.
    public async Task ProcesarAsync(Mensaje mensaje, CancellationToken cancellationToken)
    {
        try { await ProcesarSinAislarAsync(mensaje, cancellationToken); }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(
                "La detección de alerta crítica del mensaje {MensajeId} falló; la ingesta sigue. {Diagnostico}",
                mensaje.Id, DiagnosticoExcepcion.Describir(ex));
        }
    }

    private async Task ProcesarSinAislarAsync(Mensaje mensaje, CancellationToken cancellationToken)
    {
        // Un autorrespondedor o un aviso de plataforma no es un caso crítico aunque cite expresiones legales.
        if (mensaje.Direccion != DireccionMensaje.Entrante || mensaje.EsAutomatico || tenantActual.TenantId is not { } tenantId) return;
        var reglas = opciones.CurrentValue.ExpresionesPorOperadorCae.GetValueOrDefault(tenantId);
        var coincidencia = DetectorExpresionesCriticas.Detectar(mensaje, reglas);
        // Una sola Pendiente por hilo. Las decisiones previas solo cuentan para las citas del caso ya resuelto.
        if (coincidencia is null || await repositorio.ObtenerPendientePorConversacionAsync(mensaje.ConversacionId, cancellationToken) is not null) return;

        try
        {
            if (DetectorExpresionesCriticas.PuedeContenerCitas(mensaje))
            {
                var resueltos = await repositorio.ObtenerCuerposResueltosAsync(mensaje.ConversacionId, mensaje.Id, cancellationToken);
                if (resueltos.Count > 0)
                    coincidencia = DetectorExpresionesCriticas.Detectar(mensaje, reglas, resueltos);
            }
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning("Se conserva la detección inicial del mensaje {MensajeId} al consultar las citas. {Diagnostico}",
                mensaje.Id, DiagnosticoExcepcion.Describir(ex));
        }
        if (coincidencia is null) return;

        var alerta = new AlertaCriticaConversacion(mensaje, coincidencia.Texto, coincidencia.Expresion, tenantId, DateTime.UtcNow);
        // La indisponibilidad de la segunda opinión nunca impide la alerta determinista. Sin Nivel 0
        // el texto no sale al proveedor de IA.
        try
        {
            if (await instruccionTratamientoIa.EstaHabilitadaAsync(tenantId, cancellationToken)
                && await segundaOpinion.EvaluarAsync(coincidencia.Texto, cancellationToken) is { Confianza: >= 0 and <= 100 } opinion)
                alerta.AnotarSegundaOpinion(opinion.EsCritica, opinion.Confianza);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            logger.LogWarning(
                "Segunda opinión de alerta crítica no disponible para el mensaje {MensajeId}. {Diagnostico}",
                mensaje.Id, DiagnosticoExcepcion.Describir(ex));
        }

        repositorio.Agregar(alerta);
        await AvisarAsync(alerta, false, cancellationToken);
    }

    /// <summary>
    /// Avisa a la Dirección CAE y a los Coordinadores CAE que ven la conversación: el aviso ya dice que hay un caso crítico y
    /// enlaza el hilo. La Dirección CAE va primero, y un fallo al buscar a los Coordinadores CAE no lanza: ni ella se queda
    /// sin aviso ni se pierde lo que quien llama vaya a guardar con él (la alerta o su confirmación).
    /// </summary>
    public async Task AvisarAsync(AlertaCriticaConversacion alerta, bool confirmada, CancellationToken cancellationToken)
    {
        if (tenantActual.TenantId is not { } tenantId || alerta.OperadorCaeTenantId != tenantId)
            throw new InvalidOperationException("La alerta debe permanecer en el Tenant propietario del buzón.");

        var direccion = (await directorio.ObtenerCuentasActivasConRolAsync(tenantId, "DireccionCae", cancellationToken)).ToHashSet();
        AgregarAvisos(direccion, alerta, confirmada);

        try
        {
            var coordinadores = (await directorio.ObtenerCuentasActivasConRolAsync(tenantId, "CoordinadorCae", cancellationToken))
                .Except(direccion).ToList();
            AgregarAvisos(await coordinadoresQueVen.FiltrarAsync(alerta.ConversacionId, coordinadores, cancellationToken), alerta, confirmada);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(
                "La alerta crítica {AlertaId} se avisa solo a la Dirección CAE: no se pudo saber qué Coordinadores CAE ven la conversación. {Diagnostico}",
                alerta.Id, DiagnosticoExcepcion.Describir(ex));
        }
    }

    private void AgregarAvisos(IEnumerable<Guid> destinatarios, AlertaCriticaConversacion alerta, bool confirmada)
    {
        foreach (var persona in destinatarios)
            notificaciones.Agregar(new NotificacionUsuario(persona,
                confirmada ? "Caso crítico confirmado y derivado" : "Posible caso crítico",
                confirmada ? "La Dirección CAE o el Coordinador CAE ha confirmado el caso para su atención." : "Hay una conversación que requiere revisión de la Dirección CAE o del Coordinador CAE.",
                EnlaceAConversacion.Para(alerta.ConversacionId), "Revisar conversación",
                // El aviso «derivado» lleva como evento de origen la Incidencia registrada: el Deshacer lo retira por ella.
                eventoOrigenId: confirmada ? alerta.IncidenciaId : null));
    }
}
