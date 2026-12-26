using CaeManager.Domain.Common;

namespace CaeManager.Domain.Comunicaciones;

/// <summary>
/// Un archivo adjunto a un <see cref="Mensaje"/> — entrante (recibido
/// de verdad por Graph) o saliente (subido por un Gestor CAE al responder).
/// El contenido en sí vive en <c>IFileStorageService</c> (mismo servicio que
/// los PDFs de Documento, ver Project-Hydra-Negocio/tecnico/ARQUITECTURA-INTEGRACIONES.md § 12.3: "no un
/// storage paralelo") — <see cref="ArchivoUrl"/> es el identificador opaco
/// que devuelve ese servicio, nunca la ruta real ni una URL pública.
/// </summary>
public class AdjuntoMensaje : EntidadConTenant, IVersionable
{
    public const int LongitudMaximaNombreArchivo = 260;

    public const int LongitudMaximaTipoContenido = 150;

    /// <summary>El de un archivo del que no se sabe qué es.</summary>
    public const string TipoContenidoPorDefecto = "application/octet-stream";

    public const int LongitudMaximaArchivoUrl = 500;
    public const int LongitudMaximaMotivoRechazo = 500;

    public Guid MensajeId { get; private set; }
    public string NombreArchivo { get; private set; } = string.Empty;
    public string TipoContenido { get; private set; } = string.Empty;
    public long TamanoBytes { get; private set; }
    public string ArchivoUrl { get; private set; } = string.Empty;

    /// <summary>
    /// Imagen del cuerpo del correo (una firma, una captura pegada), no un adjunto que el remitente adjuntó. Solo lo es si
    /// se cumplen las tres a la vez: Graph lo marca con <c>isInline</c>, su tipo es una imagen (<c>image/*</c>) y el HTML
    /// del cuerpo del mismo mensaje cita su <c>contentId</c> como <c>cid:</c>. Ante la duda, el adjunto se muestra: el
    /// <c>isInline</c> de Graph por sí solo no basta, porque también marca así un PDF de un correo en RTF o las fotos del
    /// iPhone que el cuerpo no cita. Quien lo decide es la ingesta de correo, no esta entidad, que solo guarda el
    /// resultado. Se fija al crearlo y no cambia. Es false salvo que la ingesta de correo lo decida: en los salientes, en
    /// los sembrados, en los entrantes de WhatsApp y en los ingeridos antes de que existiera, false significa «no
    /// evaluado», no «comprobado que no es en línea». Un adjunto en línea se guarda igual que cualquier otro.
    /// </summary>
    public bool IsInline { get; private set; }

    /// <summary>
    /// Quien reparte y quien da el alta pueden coincidir: la transición a Asignado se guarda con el Documento, y este
    /// token decide ese guardado. Si el adjunto cambió desde que se leyó, no queda ni transición ni Documento.
    /// </summary>
    public Guid Version { get; private set; } = Guid.NewGuid();

    public EstadoRepartoAdjunto EstadoReparto { get; private set; }

    /// <summary>Destino propuesto: un Trabajador o una Empresa, nunca los dos. Una vez asignado, el que recibió el Documento.</summary>
    public Guid? DestinoTrabajadorId { get; private set; }
    public Guid? DestinoEmpresaId { get; private set; }
    public Guid? TipoDocumentoPropuestoId { get; private set; }

    public string? MotivoRechazo { get; private set; }
    public Guid? ResueltoPorUsuarioId { get; private set; }
    public DateTime? ResueltoEnUtc { get; private set; }

    /// <summary>El Documento que salió de este adjunto, si se asignó.</summary>
    public Guid? DocumentoId { get; private set; }

    /// <summary>
    /// Cuándo lo guardó la ingesta de correo o de WhatsApp (DN-K, 2026-11-22). Solo lo fijan esos dos puntos de entrada,
    /// con <see cref="RegistrarIngesta"/>; es null en los adjuntos que se envían, en los sembrados y en los ingeridos antes
    /// de que existiera. La lectura en segundo plano por Vega mide su ventana con esta fecha, no con la de envío del
    /// mensaje, y no lee los adjuntos que la tienen null.
    /// </summary>
    public DateTime? FechaIngestaUtc { get; private set; }

    public bool EstaPendiente => EstadoReparto == EstadoRepartoAdjunto.Pendiente;

    /// <summary>Sella la hora de ingesta. Una sola vez: un adjunto no se ingiere dos veces.</summary>
    public void RegistrarIngesta(DateTime ahoraUtc)
    {
        if (FechaIngestaUtc is not null)
            throw new InvalidOperationException("La hora de ingesta de un adjunto se fija una sola vez.");

        FechaIngestaUtc = ahoraUtc;
    }

    private AdjuntoMensaje()
    {
    }

    public AdjuntoMensaje(
        Guid mensajeId, string nombreArchivo, string tipoContenido, long tamanoBytes, string archivoUrl, bool isInline = false)
    {
        if (mensajeId == Guid.Empty)
            throw new ArgumentException("El adjunto debe pertenecer a un mensaje.", nameof(mensajeId));
        if (string.IsNullOrWhiteSpace(nombreArchivo))
            throw new ArgumentException("El adjunto debe tener un nombre de archivo.", nameof(nombreArchivo));
        if (nombreArchivo.Length > LongitudMaximaNombreArchivo)
            throw new ArgumentException($"El nombre del archivo no puede superar {LongitudMaximaNombreArchivo} caracteres.", nameof(nombreArchivo));
        if (string.IsNullOrWhiteSpace(tipoContenido))
            throw new ArgumentException("El adjunto debe tener un tipo de contenido.", nameof(tipoContenido));
        if (tipoContenido.Length > LongitudMaximaTipoContenido)
            throw new ArgumentException($"El tipo de contenido no puede superar {LongitudMaximaTipoContenido} caracteres.", nameof(tipoContenido));
        if (tamanoBytes < 0)
            throw new ArgumentException("El tamaño no puede ser negativo.", nameof(tamanoBytes));
        if (string.IsNullOrWhiteSpace(archivoUrl))
            throw new ArgumentException("El adjunto debe tener un archivo guardado.", nameof(archivoUrl));
        if (archivoUrl.Length > LongitudMaximaArchivoUrl)
            throw new ArgumentException($"La referencia de archivo no puede superar {LongitudMaximaArchivoUrl} caracteres.", nameof(archivoUrl));

        MensajeId = mensajeId;
        NombreArchivo = nombreArchivo.Trim();
        TipoContenido = tipoContenido.Trim();
        TamanoBytes = tamanoBytes;
        ArchivoUrl = archivoUrl;
        IsInline = isInline;
    }

    /// <summary>
    /// Nombre con el que la ingesta guarda un adjunto que llega: el recibido, sin nada que haga fallar su guardado. Un
    /// adjunto que se envía no se renombra con esto, pero <c>AdjuntosParaEnviar</c> rechaza antes de enviar el que esta
    /// normalización cambiaría: ampliarla restringe también lo que se puede enviar.
    /// <para>
    /// La extensión con la que el almacén guardará el resultado (<see cref="NombreArchivoDefinitivo.Extension"/>, que ignora
    /// los sufijos <c>.tmp-…</c>) es la del recibido o ninguna, nunca otra: dar a un archivo un tipo que quien lo envió no
    /// declaró lo colaría como admitido. Un nombre que pasa de <see cref="LongitudMaximaNombreArchivo"/> se normaliza antes
    /// de mirarla, quitándole los espacios de los extremos: «….pdf » cuenta como «.pdf».
    /// </para>
    /// <para>
    /// El nombre largo se corta por el final de la parte anterior a la extensión. Si no tiene, sus puntos pasan a «_» antes de
    /// cortar, para que el corte no deje «….pdf» de un «….pdf y más texto». El carácter nulo, que PostgreSQL no admite en un
    /// texto, pasa a «_»; no se quita, porque quitarlo convertiría «.p\0df» en «.pdf». Si está en la extensión, el nombre
    /// queda sin ninguna.
    /// </para>
    /// </summary>
    public static string NormalizarNombreArchivoRecibido(string nombreArchivo)
    {
        var recibido = nombreArchivo.Length <= LongitudMaximaNombreArchivo ? nombreArchivo : nombreArchivo.Trim();
        var extension = NombreArchivoDefinitivo.Extension(recibido);
        var nombre = recibido.Replace('\0', '_');
        if (extension.Contains('\0'))
        {
            extension = string.Empty;
            nombre = nombre.Replace('.', '_');
        }

        if (nombre.Length <= LongitudMaximaNombreArchivo)
            return nombre;

        // Una extensión acabada en espacio solo aparece aquí al quitar un sufijo temporal («.pdf .tmp-1»). El constructor
        // recorta los extremos del nombre, así que conservarla la cambiaría por «.pdf».
        if (extension.Length == 0 || char.IsWhiteSpace(extension[^1]))
            return CortarSinPartirCaracter(nombre.Replace('.', '_'), LongitudMaximaNombreArchivo);

        var definitivo = NombreArchivoDefinitivo.SinSufijosTemporales(nombre);
        return CortarSinPartirCaracter(definitivo[..^extension.Length], LongitudMaximaNombreArchivo - extension.Length)
            + definitivo[^extension.Length..];
    }

    /// <summary>
    /// Tipo de contenido con el que la ingesta guarda un adjunto que llega: el recibido, o
    /// <see cref="TipoContenidoPorDefecto"/> si falta, no cabe en <see cref="LongitudMaximaTipoContenido"/> o lleva el
    /// carácter nulo. No se recorta: medio tipo de contenido es otro tipo.
    /// </summary>
    /// <param name="alternativo">El que vale, con las mismas condiciones, si el recibido no se puede guardar.</param>
    public static string NormalizarTipoContenidoRecibido(string? tipoContenido, string? alternativo = null)
    {
        return Guardable(tipoContenido) ?? Guardable(alternativo) ?? TipoContenidoPorDefecto;

        // La longitud se mira en lo recibido, como en el constructor: recortarlo antes daría por bueno uno que no cabía.
        static string? Guardable(string? tipo) =>
            string.IsNullOrWhiteSpace(tipo) || tipo.Length > LongitudMaximaTipoContenido || tipo.Contains('\0') ? null : tipo.Trim();
    }

    /// <summary>El texto si cabe; si no, cortado sin dejar suelta la primera mitad de un par sustituto.</summary>
    internal static string CortarSinPartirCaracter(string texto, int maximo) =>
        texto.Length <= maximo ? texto : texto[..(char.IsHighSurrogate(texto[maximo - 1]) ? maximo - 1 : maximo)];

    public void FijarDestino(Guid? trabajadorId, Guid? empresaId, Guid? tipoDocumentoId)
    {
        ExigirPendiente();
        if (trabajadorId is not null && empresaId is not null)
            throw new InvalidOperationException("El destino es un Trabajador o una Empresa, no los dos.");

        DestinoTrabajadorId = trabajadorId;
        DestinoEmpresaId = empresaId;
        TipoDocumentoPropuestoId = tipoDocumentoId;
    }

    public void MarcarAsignado(Guid documentoId, Guid? usuarioId, DateTime ahoraUtc)
    {
        ExigirPendiente();
        if (documentoId == Guid.Empty)
            throw new ArgumentException("El adjunto asignado debe apuntar a un Documento.", nameof(documentoId));

        EstadoReparto = EstadoRepartoAdjunto.Asignado;
        DocumentoId = documentoId;
        RegistrarResolucion(usuarioId, ahoraUtc);
    }

    public void Rechazar(string motivo, Guid usuarioId, DateTime ahoraUtc)
    {
        ExigirPendiente();
        if (string.IsNullOrWhiteSpace(motivo))
            throw new ArgumentException("Rechazar un adjunto exige un motivo.", nameof(motivo));
        if (motivo.Trim().Length > LongitudMaximaMotivoRechazo)
            throw new ArgumentException($"El motivo no puede superar {LongitudMaximaMotivoRechazo} caracteres.", nameof(motivo));

        EstadoReparto = EstadoRepartoAdjunto.Rechazado;
        MotivoRechazo = motivo.Trim();
        RegistrarResolucion(usuarioId, ahoraUtc);
    }

    public void Descartar(Guid usuarioId, DateTime ahoraUtc)
    {
        ExigirPendiente();
        EstadoReparto = EstadoRepartoAdjunto.Descartado;
        RegistrarResolucion(usuarioId, ahoraUtc);
    }

    /// <summary>
    /// Reserva el adjunto para dividirlo. Se guarda antes de crear el primer Documento: el token <see cref="Version"/>
    /// deja pasar una sola división, porque los Documentos de los tramos confirman por separado y no pueden deshacerse.
    /// </summary>
    public void MarcarDividido(Guid usuarioId, DateTime ahoraUtc)
    {
        ExigirPendiente();
        EstadoReparto = EstadoRepartoAdjunto.Dividido;
        RegistrarResolucion(usuarioId, ahoraUtc);
    }

    /// <summary>Devuelve a pendiente una división de la que no salió ningún Documento. No es una decisión de una persona.</summary>
    public void DeshacerDivision()
    {
        if (EstadoReparto != EstadoRepartoAdjunto.Dividido)
            throw new InvalidOperationException("Solo se deshace la división de un adjunto dividido.");

        EstadoReparto = EstadoRepartoAdjunto.Pendiente;
        ResueltoPorUsuarioId = null;
        ResueltoEnUtc = null;
    }

    /// <summary>Deshace un rechazo o un descarte. Un adjunto asignado o dividido no se reabre: sus Documentos ya existen.</summary>
    public void Reabrir()
    {
        if (EstadoReparto is not (EstadoRepartoAdjunto.Rechazado or EstadoRepartoAdjunto.Descartado))
            throw new InvalidOperationException("Solo se reabre un adjunto rechazado o descartado.");

        EstadoReparto = EstadoRepartoAdjunto.Pendiente;
        MotivoRechazo = null;
        ResueltoPorUsuarioId = null;
        ResueltoEnUtc = null;
    }

    private void ExigirPendiente()
    {
        if (!EstaPendiente)
            throw new InvalidOperationException("Este adjunto ya está resuelto.");
    }

    private void RegistrarResolucion(Guid? usuarioId, DateTime ahoraUtc)
    {
        ResueltoPorUsuarioId = usuarioId;
        ResueltoEnUtc = ahoraUtc;
    }
}
