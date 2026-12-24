using CaeManager.Domain.Common;

namespace CaeManager.Domain.Comunicaciones;

/// <summary>
/// Un mensaje individual dentro del hilo de una Conversacion — mismo
/// patrón de entidad hija con TenantId propio que VisitaTrabajador.
/// MensajeExternoId (P3-33) es el Message-ID de Graph — clave de
/// idempotencia ante reintentos de notificación de webhook; null en
/// mensajes creados a mano, respondidos sin conexión real, o sembrados como
/// datos de prueba.
/// </summary>
public class Mensaje : EntidadConTenant
{
    public const int LongitudMaximaMensajeExternoId = 300;

    private readonly List<AdjuntoMensaje> _adjuntos = [];

    public const int LongitudMaximaErrorEntrega = 500;

    /// <summary>
    /// Tope defensivo (auditoría módulo 6): sin límite, un cuerpo entrante
    /// (correo o WhatsApp) podía crecer sin cota — nunca un límite real de
    /// ningún proveedor, solo el vector de abuso más barato de cerrar aquí.
    /// Se trunca, nunca se rechaza: mismo criterio que <see cref="ErrorEntrega"/>
    /// — un mensaje entrante real no debe perderse por pasarse de una cota
    /// defensiva.
    /// </summary>
    public const int LongitudMaximaCuerpoHtml = 1024 * 1024;

    public Guid ConversacionId { get; private set; }
    public DireccionMensaje Direccion { get; private set; }

    /// <summary>
    /// Canal por el que viajó este mensaje concreto — paso 1 del rediseño
    /// Communication Workspace (Project-Hydra-Negocio/tecnico/docs/COMUNICACIONES.md § 16.1/13.1). Hoy
    /// coincide siempre con <see cref="Conversacion.Canal"/> (una
    /// conversación todavía no mezcla canales); es el fundamento sobre el
    /// que se construirán los hilos mixtos cuando exista el Conversation
    /// Matching Engine (§ 13.2) — a partir de ahí un mismo hilo podrá tener
    /// mensajes con Canal distinto al de la conversación que los agrega.
    /// </summary>
    public CanalConversacion Canal { get; private set; }

    /// <summary>Email del remitente en el canal Correo; teléfono E.164 en el canal WhatsApp.</summary>
    public string Remitente { get; private set; } = string.Empty;

    public string CuerpoHtml { get; private set; } = string.Empty;
    public DateTime FechaUtc { get; private set; }

    /// <summary>
    /// Entrante: respuesta automática, no reabre ni inicia un plazo. Saliente: acuse automático del buzón o respuesta
    /// automática de la línea de WhatsApp, que no cuentan como respuesta de una persona.
    /// </summary>
    public bool EsAutomatico { get; private set; }
    public string? MensajeExternoId { get; private set; }

    /// <summary>Estado que reporta el webhook statuses[] de WhatsApp — solo mensajes salientes de ese canal; null en el resto.</summary>
    public EstadoEntregaMensaje? EstadoEntrega { get; private set; }

    /// <summary>Motivo del fallo cuando EstadoEntrega == Fallido (errors[].title de Meta).</summary>
    public string? ErrorEntrega { get; private set; }

    /// <summary>
    /// Origen del texto (issue #2007): solo en un saliente que envía una persona, fijado una sola vez por
    /// <see cref="RegistrarOrigenPersona"/> o <see cref="RegistrarOrigenDesde"/>. Null en entrantes, en salientes
    /// automáticos y en los mensajes anteriores a esta columna.
    /// </summary>
    public OrigenContenidoMensaje? OrigenContenido { get; private set; }

    /// <summary>
    /// La <see cref="RespuestaSugerida"/> revisada de la que parte el texto, cuando <see cref="OrigenContenido"/> es
    /// <see cref="OrigenContenidoMensaje.MacroRevisada"/> o <see cref="OrigenContenidoMensaje.VegaRevisada"/>; null en el resto.
    /// </summary>
    public Guid? RespuestaSugeridaId { get; private set; }

    /// <summary>El texto lo redactó Vega y una persona lo revisó: el correo saliente lleva la marca de contenido de IA.</summary>
    public bool ContenidoGeneradoPorIa => OrigenContenido == OrigenContenidoMensaje.VegaRevisada;

    public IReadOnlyList<AdjuntoMensaje> Adjuntos => _adjuntos.AsReadOnly();

    private Mensaje()
    {
    }

    public Mensaje(
        Guid conversacionId, DireccionMensaje direccion, CanalConversacion canal, string remitente, string cuerpoHtml,
        DateTime fechaUtc, string? mensajeExternoId = null, bool esAutomatico = false, Guid? mensajeId = null)
    {
        if (conversacionId == Guid.Empty)
            throw new ArgumentException("El mensaje debe pertenecer a una conversación.", nameof(conversacionId));
        if (mensajeId == Guid.Empty)
            throw new ArgumentException("El identificador del mensaje no puede estar vacío.", nameof(mensajeId));
        if (string.IsNullOrWhiteSpace(remitente))
            throw new ArgumentException("El mensaje debe tener un remitente.", nameof(remitente));
        if (string.IsNullOrWhiteSpace(cuerpoHtml))
            throw new ArgumentException("El mensaje no puede estar vacío.", nameof(cuerpoHtml));
        if (mensajeExternoId is not null && mensajeExternoId.Length > LongitudMaximaMensajeExternoId)
            throw new ArgumentException($"El Id externo no puede superar {LongitudMaximaMensajeExternoId} caracteres.", nameof(mensajeExternoId));

        if (mensajeId is { } id)
            Id = id;
        ConversacionId = conversacionId;
        Direccion = direccion;
        Canal = canal;
        Remitente = remitente.Trim();
        CuerpoHtml = cuerpoHtml.Length > LongitudMaximaCuerpoHtml ? cuerpoHtml[..LongitudMaximaCuerpoHtml] : cuerpoHtml;
        FechaUtc = fechaUtc;
        EsAutomatico = esAutomatico;
        MensajeExternoId = mensajeExternoId;
    }

    /// <summary>
    /// Progresión monótona: los webhooks de Meta llegan desordenados y un
    /// "delivered" tardío no debe pisar un "read" ya registrado. Fallido es
    /// terminal. Los estados solo aplican a salientes — un status sobre un
    /// mensaje entrante se ignora en silencio (bug del emisor, no del hilo).
    /// </summary>
    public void ActualizarEstadoEntrega(EstadoEntregaMensaje nuevoEstado, string? error = null)
    {
        if (Direccion != DireccionMensaje.Saliente) return;
        if (EstadoEntrega == EstadoEntregaMensaje.Fallido) return;
        if (EstadoEntrega is { } actual && nuevoEstado != EstadoEntregaMensaje.Fallido && nuevoEstado <= actual) return;

        EstadoEntrega = nuevoEstado;
        ErrorEntrega = nuevoEstado == EstadoEntregaMensaje.Fallido && error is not null
            ? (error.Length > LongitudMaximaErrorEntrega ? error[..LongitudMaximaErrorEntrega] : error)
            : null;
    }

    /// <summary>La persona que envía escribió el texto sin partir de una respuesta sugerida.</summary>
    public void RegistrarOrigenPersona()
    {
        ComprobarQueAdmiteOrigen();
        OrigenContenido = OrigenContenidoMensaje.Persona;
    }

    /// <summary>
    /// El texto parte de <paramref name="sugerencia"/>, que una persona revisó: <see cref="OrigenContenidoMensaje.VegaRevisada"/>
    /// si la redactó Vega, <see cref="OrigenContenidoMensaje.MacroRevisada"/> si sale de una macro. Solo una sugerencia
    /// <see cref="EstadoRespuestaSugerida.Revisada"/>: una sin revisar no puede salir. Puede ser de otro hilo del mismo
    /// buzón: un mensaje nuevo que copia el texto de una propuesta revisada en un hilo con ese destinatario parte de ella.
    /// También una <see cref="EstadoRespuestaSugerida.Descartada"/> que pasó por el redactor
    /// (<see cref="RespuestaSugerida.Insertada"/>; decisión de Chris del 2026-11-16 sobre la #2007): el origen de IA se
    /// conserva mientras su texto siga en el redactor, aunque la sugerencia se descarte o se sustituya; quien envía es una
    /// persona que lo tuvo delante. Una propuesta descartada sin insertarla, o una sin revisar
    /// (<see cref="EstadoRespuestaSugerida.Propuesta"/> o <see cref="EstadoRespuestaSugerida.SinRevisar"/>), no puede salir.
    /// </summary>
    public void RegistrarOrigenDesde(RespuestaSugerida sugerencia)
    {
        ArgumentNullException.ThrowIfNull(sugerencia);
        ComprobarQueAdmiteOrigen();
        if (!PuedeSerOrigen(sugerencia))
            throw new InvalidOperationException(
                "Solo una respuesta sugerida revisada, o descartada después de insertarla, puede ser el origen de un mensaje enviado.");

        OrigenContenido = sugerencia.Origen == OrigenRespuestaSugerida.Vega
            ? OrigenContenidoMensaje.VegaRevisada
            : OrigenContenidoMensaje.MacroRevisada;
        RespuestaSugeridaId = sugerencia.Id;
    }

    private static bool PuedeSerOrigen(RespuestaSugerida sugerencia) =>
        sugerencia.Estado == EstadoRespuestaSugerida.Revisada ||
        (sugerencia.Estado == EstadoRespuestaSugerida.Descartada && sugerencia.Insertada);

    private void ComprobarQueAdmiteOrigen()
    {
        if (Direccion != DireccionMensaje.Saliente || EsAutomatico)
            throw new InvalidOperationException("Solo un mensaje saliente que envía una persona tiene origen del contenido.");
        if (OrigenContenido is not null)
            throw new InvalidOperationException("El origen del contenido de un mensaje se fija una sola vez.");
    }

    public AdjuntoMensaje AgregarAdjunto(
        string nombreArchivo, string tipoContenido, long tamanoBytes, string archivoUrl, bool isInline = false)
    {
        var adjunto = new AdjuntoMensaje(Id, nombreArchivo, tipoContenido, tamanoBytes, archivoUrl, isInline);
        _adjuntos.Add(adjunto);
        return adjunto;
    }

    /// <summary>
    /// Traslada este mensaje a otra Conversacion — solo lo llama
    /// <see cref="Conversacion.AbsorberMensajesDe"/> al confirmar una
    /// vinculación propuesta por el Conversation Matching Engine
    /// (Project-Hydra-Negocio/tecnico/docs/COMUNICACIONES.md § 13.2). El mensaje conserva su propio
    /// <see cref="Canal"/>: es exactamente lo que hace nacer un hilo mixto de
    /// verdad.
    /// </summary>
    public void ReasignarConversacion(Guid nuevaConversacionId)
    {
        if (nuevaConversacionId == Guid.Empty)
            throw new ArgumentException("La nueva conversación no puede estar vacía.", nameof(nuevaConversacionId));

        ConversacionId = nuevaConversacionId;
    }
}
