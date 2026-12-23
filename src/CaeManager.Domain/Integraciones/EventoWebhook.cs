using CaeManager.Domain.Common;

namespace CaeManager.Domain.Integraciones;

/// <summary>
/// Cola de ingesta de notificaciones de Microsoft Graph y WhatsApp Cloud API
/// — persistida ANTES de procesar (ver Project-Hydra-Negocio/tecnico/ARQUITECTURA-INTEGRACIONES.md § 6.4:
/// el endpoint de webhook nunca procesa de forma síncrona dentro del request
/// entrante, solo guarda esto y responde 202). Un <c>IHostedService</c>
/// aparte la consume por proveedor.
/// </summary>
public class EventoWebhook : EntidadConTenant
{
    public const int LongitudMaximaError = 1000;

    /// <summary>Tras este número de intentos fallidos se da por perdido (<see cref="EstadoEventoWebhook.DescartadoDefinitivo"/>) para no reintentar indefinidamente un payload roto.</summary>
    public const int MaximoIntentos = 5;

    /// <summary>
    /// Tope de <see cref="Intentos"/> contando las recuperaciones que no se pudieron guardar, que también suman uno
    /// (<c>IEventoWebhookRepository.AplazarRecuperacionAsync</c>). Es mayor que <see cref="MaximoIntentos"/> para que un fallo
    /// pasajero al descartarlo tenga más ocasiones; alcanzado, el evento deja de reintentarse.
    /// </summary>
    public const int MaximoIntentosConRecuperacionFallida = 2 * MaximoIntentos;

    private const int BackoffBaseSegundos = 10;
    private const int BackoffMaximoSegundos = 300;

    /// <summary>Marcador que reemplaza el contenido tras <see cref="RedactarPayload"/> — nunca vacío, para no romper la restricción NOT NULL ni el invariante "el evento no puede tener un payload vacío" del constructor.</summary>
    public const string MarcadorPayloadRedactado = "[redactado por retención]";

    public Guid ConexionIntegracionId { get; private set; }
    public string PayloadCrudo { get; private set; } = string.Empty;
    public EstadoEventoWebhook Estado { get; private set; } = EstadoEventoWebhook.Pendiente;
    public int Intentos { get; private set; }
    public string? ErrorProcesado { get; private set; }
    public DateTime FechaRecepcionUtc { get; private set; }
    public DateTime? IniciadoEnUtc { get; private set; }

    /// <summary>
    /// True una vez que <see cref="RedactarPayload"/> ha reemplazado el
    /// contenido real (auditoría módulo 6): el payload crudo de WhatsApp/
    /// Graph contiene PHI/PII (cuerpos, teléfonos, nombres) que no hace
    /// falta conservar una vez el evento terminó — ni para reintentar (ya no
    /// se va a reintentar, ver <see cref="Estado"/>) ni para depurar pasada
    /// la ventana de retención. Bandera explícita en vez de comparar contra
    /// <see cref="MarcadorPayloadRedactado"/>: barata de indexar y no
    /// depende de que el marcador nunca coincida por casualidad con un
    /// payload real.
    /// </summary>
    public bool PayloadRedactado { get; private set; }

    /// <summary>No antes de esta hora vuelve a ser candidato a reclamo tras un fallo transitorio. Ver <see cref="TrabajoAnalisisDocumento"/> para el mismo razonamiento.</summary>
    public DateTime? SiguienteIntentoEnUtc { get; private set; }

    /// <summary>
    /// Solo en un evento de recuperación del hueco de correo (<see cref="CrearRecuperacion"/>): la recepción del correo
    /// más antiguo que trae. Si el evento se descarta sin ingerirse, la marca del hueco de su conexión retrocede hasta
    /// aquí (<see cref="ConexionIntegracion.RegistrarNotificacionDescartada"/>), no solo hasta la recepción del evento
    /// menos el retraso de Graph. Null en una notificación del webhook.
    /// </summary>
    public DateTime? CubreDesdeUtc { get; private set; }

    /// <summary>Es un evento de recuperación del hueco, no una notificación del webhook.</summary>
    public bool EsRecuperacionHueco => CubreDesdeUtc is not null;

    private EventoWebhook()
    {
    }

    /// <summary>
    /// Evento que la recuperación del hueco encola con un lote de Ids de una página del listado del buzón (a lo sumo
    /// <c>RecuperacionHuecoCorreoService.MaximoMensajesPorEvento</c>; una página da uno o varios): la ingesta lo procesa
    /// como una notificación (misma puerta, misma deduplicación por mensaje), y <paramref name="cubreDesdeUtc"/>, la
    /// recepción más antigua del lote, queda para el descarte.
    /// </summary>
    public static EventoWebhook CrearRecuperacion(Guid conexionIntegracionId, string payloadCrudo, DateTime cubreDesdeUtc) =>
        new(conexionIntegracionId, payloadCrudo) { CubreDesdeUtc = cubreDesdeUtc };

    public EventoWebhook(Guid conexionIntegracionId, string payloadCrudo)
    {
        if (conexionIntegracionId == Guid.Empty)
            throw new ArgumentException("El evento debe pertenecer a una conexión.", nameof(conexionIntegracionId));
        if (string.IsNullOrWhiteSpace(payloadCrudo))
            throw new ArgumentException("El evento no puede tener un payload vacío.", nameof(payloadCrudo));

        ConexionIntegracionId = conexionIntegracionId;
        PayloadCrudo = payloadCrudo;
        Estado = EstadoEventoWebhook.Pendiente;
        Intentos = 0;
        FechaRecepcionUtc = DateTime.UtcNow;
    }

    /// <summary>
    /// Reclamo por parte del consumidor — ver
    /// <c>IEventoWebhookRepository.ReclamarSiguientePendienteAsync</c>, que
    /// llama a esto dentro de la misma transacción corta que el <c>FOR
    /// UPDATE SKIP LOCKED</c> que lo selecciona. También lo renueva
    /// <c>IEventoWebhookRepository.RenovarReclamoAsync</c> al repetir una ingesta.
    /// </summary>
    public void MarcarEnProceso()
    {
        Estado = EstadoEventoWebhook.Procesando;
        IniciadoEnUtc = DateTime.UtcNow;
        SiguienteIntentoEnUtc = null;
    }

    /// <summary>Apagado cooperativo a mitad de ingesta — ver <see cref="TrabajoAnalisisDocumento.DevolverAPendienteTrasCancelacion"/> para el mismo razonamiento.</summary>
    public void DevolverAPendienteTrasCancelacion()
    {
        if (Estado != EstadoEventoWebhook.Procesando) return;

        Estado = EstadoEventoWebhook.Pendiente;
        IniciadoEnUtc = null;
        SiguienteIntentoEnUtc = null;
    }

    public void MarcarProcesado()
    {
        Estado = EstadoEventoWebhook.Completado;
        ErrorProcesado = null;
        IniciadoEnUtc = null;
        SiguienteIntentoEnUtc = null;
    }

    /// <summary>
    /// Backoff exponencial con jitter antes de volver a
    /// <see cref="EstadoEventoWebhook.Pendiente"/> — ver
    /// <see cref="TrabajoAnalisisDocumento.RegistrarFallo"/> para el mismo
    /// razonamiento (sin esto, un proveedor caído agotaba
    /// <see cref="MaximoIntentos"/> en el siguiente sondeo, segundos después,
    /// en vez de darle tiempo a recuperarse).
    /// </summary>
    public void RegistrarFallo(string mensaje)
    {
        if (string.IsNullOrWhiteSpace(mensaje))
            throw new ArgumentException("El fallo debe describir qué pasó.", nameof(mensaje));

        Intentos++;
        ErrorProcesado = mensaje.Length > LongitudMaximaError ? mensaje[..LongitudMaximaError] : mensaje;
        IniciadoEnUtc = null;

        if (Intentos >= MaximoIntentos)
        {
            Estado = EstadoEventoWebhook.DescartadoDefinitivo;
            SiguienteIntentoEnUtc = null;
            return;
        }

        Estado = EstadoEventoWebhook.Pendiente;

        var backoffSegundos = Math.Min(BackoffMaximoSegundos, BackoffBaseSegundos * Math.Pow(2, Intentos - 1));
        var jitter = TimeSpan.FromMilliseconds(Random.Shared.Next(0, 3_000));
        SiguienteIntentoEnUtc = DateTime.UtcNow + TimeSpan.FromSeconds(backoffSegundos) + jitter;
    }

    /// <summary>
    /// Cada cuánto vuelve a mirarse un evento en espera de que su conexión se verifique. La verificación cambia
    /// como mucho una vez por ciclo de renovación (o al reactivar), así que mirar más a menudo no adelanta nada.
    /// </summary>
    public static readonly TimeSpan IntervaloEsperaVerificacion = TimeSpan.FromMinutes(15);

    /// <summary>
    /// Desde la recepción, cuánto espera un evento a que su conexión se verifique antes de quedar
    /// <see cref="EstadoEventoWebhook.Retenido"/>: tres ciclos de renovación. Más allá, seguir reintentándolo
    /// cada <see cref="IntervaloEsperaVerificacion"/> no tiene sentido; la conexión tiene un problema que alguien
    /// tiene que mirar, y Conexiones lo avisa.
    /// </summary>
    public static readonly TimeSpan TopeEsperaVerificacion = TimeSpan.FromHours(72);

    /// <summary>
    /// La conexión está Habilitada pero sin identidad verificada: el evento espera, sin gastar ninguno de los
    /// <see cref="MaximoIntentos"/> (con el backoff de <see cref="RegistrarFallo"/> se agotarían en unos dos minutos
    /// y el correo se perdería). Pasado <see cref="TopeEsperaVerificacion"/> desde su recepción queda
    /// <see cref="EstadoEventoWebhook.Retenido"/>, nunca descartado.
    /// </summary>
    public void EsperarVerificacion(string motivo, DateTime ahoraUtc)
    {
        if (string.IsNullOrWhiteSpace(motivo))
            throw new ArgumentException("La espera debe decir por qué.", nameof(motivo));

        ErrorProcesado = motivo.Length > LongitudMaximaError ? motivo[..LongitudMaximaError] : motivo;
        IniciadoEnUtc = null;

        if (ahoraUtc - FechaRecepcionUtc >= TopeEsperaVerificacion)
        {
            Estado = EstadoEventoWebhook.Retenido;
            SiguienteIntentoEnUtc = null;
            return;
        }

        Estado = EstadoEventoWebhook.Pendiente;
        SiguienteIntentoEnUtc = ahoraUtc + IntervaloEsperaVerificacion;
    }

    /// <summary>La conexión de un evento <see cref="EstadoEventoWebhook.Retenido"/> vuelve a estar verificada: se reintenta ya.</summary>
    public void Liberar()
    {
        if (Estado != EstadoEventoWebhook.Retenido) return;

        Estado = EstadoEventoWebhook.Pendiente;
        SiguienteIntentoEnUtc = null;
    }

    /// <summary>
    /// Un evento que quedó "Procesando" cuando el proceso se cayó o se
    /// redesplegó a mitad de ingesta no vuelve solo — ver
    /// <see cref="TrabajoAnalisisDocumento.RecuperarSiEstancado"/> para el
    /// mismo razonamiento. <c>IEventoWebhookRepository.RecuperarEstancadoAsync</c>
    /// lo llama con la fila bloqueada, para no decidir sobre un plazo que otro
    /// proceso acaba de renovar.
    /// </summary>
    public void RecuperarSiEstancado(TimeSpan umbral, DateTime ahoraUtc)
    {
        if (Estado != EstadoEventoWebhook.Procesando) return;
        if (IniciadoEnUtc is null || ahoraUtc - IniciadoEnUtc.Value < umbral) return;

        RegistrarFallo("Recuperado tras quedar en \"Procesando\" sin terminar (proceso reiniciado o caído).");
    }

    /// <summary>
    /// Reemplaza <see cref="PayloadCrudo"/> por <see cref="MarcadorPayloadRedactado"/>
    /// — solo permitido sobre un evento en un estado terminal
    /// (<see cref="EstadoEventoWebhook.Completado"/> o
    /// <see cref="EstadoEventoWebhook.DescartadoDefinitivo"/>): uno
    /// <see cref="EstadoEventoWebhook.Pendiente"/> o
    /// <see cref="EstadoEventoWebhook.Procesando"/> todavía puede necesitar
    /// el contenido real para reintentar (auditoría módulo 6, hallazgo de
    /// retención de PayloadCrudo).
    /// </summary>
    public void RedactarPayload()
    {
        if (Estado != EstadoEventoWebhook.Completado && Estado != EstadoEventoWebhook.DescartadoDefinitivo)
        {
            throw new InvalidOperationException(
                "Solo se puede redactar el payload de un evento en un estado terminal (Completado o DescartadoDefinitivo).");
        }

        if (PayloadRedactado) return;

        PayloadCrudo = MarcadorPayloadRedactado;
        PayloadRedactado = true;
    }
}
