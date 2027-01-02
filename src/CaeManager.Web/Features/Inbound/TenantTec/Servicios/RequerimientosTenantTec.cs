using CaeManager.Domain.Documentos;
using CaeManager.Application.Inbound.AutorizacionesLectura;
using CaeManager.Application.Inbound.AutorizacionesLectura.Queries.ObtenerRequerimientosTec;

namespace CaeManager.Web.Features.Inbound.TenantTec.Servicios;

/// <summary>
/// Estado de un requerimiento visto por el Tenant TEC (el Usuario único de la Empresa que aporta
/// documentación a sus Clientes empresariales). El nombre de cada valor es el código que viaja en la
/// franja de estados de la pantalla.
/// </summary>
public enum EstadoRequerimientoTec
{
    Rechazado,
    PendienteDeSubir,
    Incompleto,
    PendienteDeValidar,
    Validado,
    Guardado,
}

public enum VigenciaRequerimientoTec
{
    SinVigencia,
    Vigente,
    Proximo,
    Urgente,
    Vencido,
    VencidoEnTolerancia,
}

public enum EntidadRequerimientoTec
{
    Empresa,
    Trabajador,
    Vehiculo,
}

public enum AccionRequerimientoTec
{
    Ninguna,
    Subir,
    Firmar,

    /// <summary>
    /// Hay un documento a la espera y se puede subir otro que lo sustituye. No es algo pendiente de quien lo ve, así que no cuenta
    /// como tal. En el certificado de aptitud sale igual esté validado o no: esa fila no lleva el veredicto.
    /// </summary>
    SubirOtro,
}

public enum LecturaCampoTec
{
    Correcto,
    Aviso,
    Error,
}

/// <summary>Un campo del criterio de aceptación leído automáticamente del último documento.</summary>
public sealed record CriterioLecturaTec(string Campo, LecturaCampoTec Resultado);

/// <summary>Un nivel (Legal, Actividad, Centro, Riesgo) que pide el mismo documento.</summary>
public sealed record NivelRequerimientoTec(string Nivel);

/// <summary>
/// Un documento del historial del requerimiento. <paramref name="Fecha"/> es la de la decisión del Tenant TCE, no la de subida.
/// <paramref name="SubidoPor"/> identifica a quien lo aportó cuando se conoce;
/// <paramref name="AportadoPorAutorizacionUnica"/> distingue el que llegó solo desde la
/// documentación de la Empresa.
/// </summary>
public sealed record VersionDocumentoTec(
    Guid Id,
    DateTimeOffset Fecha,
    EstadoRequerimientoTec Estado,
    string? SubidoPor,
    bool AportadoPorAutorizacionUnica,
    string? Motivo,
    DateOnly? Emision);

/// <summary>
/// El otro documento subido mientras el Validado sigue contando (decisión del 2026-12-18): el requerimiento conserva su estado
/// y su vigencia hasta que el Tenant TCE lo gestione. <paramref name="Estado"/> es el de este documento: Pendiente de validar,
/// Guardado, Rechazado o Incompleto. Fecha y motivo solo acompañan al rechazo.
/// </summary>
public sealed record SustitutaTec(EstadoRequerimientoTec Estado, DateTimeOffset? Fecha = null, string? Motivo = null);

/// <summary>
/// Un requerimiento que un Cliente empresarial pide al Tenant TEC, con lo necesario para listarlo,
/// abrir su detalle y subirle el documento. <paramref name="RevisionParaElPago"/> es Rechazado o Incompleto cuando el documento
/// Validado permite el acceso, pero hay que corregirlo para un nivel que no lo bloquea. <paramref name="Original"/> es la
/// referencia del documento que una subida sustituiría. Con <paramref name="OtroOriginalVigente"/> no se ofrece subir porque el
/// documento vigente no es el que enseña la fila. <paramref name="ProblemaTipo"/> dice por qué no se ofrece subir cuando el
/// catálogo propio no tiene un tipo utilizable con el nombre que pide el Tenant TCE, e <paramref name="Impedimento"/>, por las
/// demás causas que dependen de lo pedido y de los documentos propios, nunca del veredicto. <paramref name="InicioContrato"/> es la
/// fecha de inicio del contrato de acceso que pide el requerimiento; nula si la lectura de la entrega no la trae.
/// <paramref name="DocumentoQueCubre"/> es el tipo equivalente cuyo documento describe la fila, y su acción actualiza ese documento;
/// nulo si es el tipo pedido. Entonces <paramref name="SubidaTipoPedido"/> es la misma fila vista solo con el tipo pedido, para
/// subirlo aparte. <paramref name="TambienVale"/> nombra los tipos equivalentes que cubrirían el requerimiento entero.
/// </summary>
public sealed record RequerimientoTec(
    Guid Id,
    string ClienteEmpresarial,
    string Nombre,
    string Empresa,
    string? PapelEmpresa,
    EntidadRequerimientoTec Entidad,
    string ReferenciaEntidad,
    string? AmbitoEntidad,
    string Centro,
    EstadoRequerimientoTec Estado,
    VigenciaRequerimientoTec Vigencia,
    DateOnly? Hasta,
    int Vigencias,
    string? Motivo,
    string? Falta,
    string? Criterio,
    AccionRequerimientoTec Accion,
    bool AdmiteSubida,
    bool HayDocumento,
    bool EsAptitudMedica,
    IReadOnlyList<CriterioLecturaTec> Lectura,
    IReadOnlyList<NivelRequerimientoTec> Niveles,
    IReadOnlyList<VersionDocumentoTec> Historial,
    EstadoEntregaTec Entrega = EstadoEntregaTec.NoDisponible,
    SustitutaTec? Sustituta = null,
    EstadoRequerimientoTec? RevisionParaElPago = null,
    OriginalParaCorreccionTec? Original = null,
    bool OtroOriginalVigente = false,
    ProblemaTipoPropioTec? ProblemaTipo = null,
    ImpedimentoSubidaTec? Impedimento = null,
    DateOnly? InicioContrato = null,
    bool SeResuelveEnQuienLee = false,
    string? DocumentoQueCubre = null,
    string? TambienVale = null,
    RequerimientoTec? SubidaTipoPedido = null)
{
    public Guid ContratoAccesoId { get; init; }
    public DestinatarioDocumento? DestinoPropuesto { get; init; }
    public string? NombreDestinatario { get; init; }
    public string TipoQueSeSube => DocumentoQueCubre ?? Nombre;

    // Un original vencido puede seguir disponible para la sustitución aunque no dé cobertura.
    internal OriginalParaCorreccionTec? OriginalConArchivo =>
        Original is { Fechas.SinArchivo: false } original && original.DocumentoId != Guid.Empty ? original : null;
    internal bool MostrarVisor => HayDocumento || OriginalConArchivo is not null;

    /// <summary>El documento de identidad del Trabajador, ya enmascarado (cuatro últimos caracteres); vacío en la Empresa.</summary>
    public string DocumentoEntidad { get; init; } = string.Empty;

    /// <summary>De quién es, con lo que distingue a dos Trabajadores del mismo nombre.</summary>
    public string EntidadIdentificada => PresentacionTenantTec.ConDocumento(ReferenciaEntidad, DocumentoEntidad);
}

/// <summary>Por qué un requerimiento no admite subir desde la pantalla, aunque haya un tipo de documento utilizable.</summary>
public enum ImpedimentoSubidaTec
{
    /// <summary>Hay más de un documento propio vigente del tipo: no se sabe cuál sustituiría la subida.</summary>
    VariosVigentes,

    /// <summary>El Cliente empresarial pide un documento hecho para él.</summary>
    DocumentoDelCliente,

    /// <summary>El Centro pide un documento hecho para él.</summary>
    DocumentoDelCentro,

    /// <summary>El Centro está de baja: no se le entrega nada más, y lo entregado queda para consulta.</summary>
    CentroEliminado,
}

/// <summary>
/// Lectura inversa de los requerimientos que los Clientes empresariales piden al Tenant TEC.
/// </summary>
/// <remarks>
/// En ejecución lo implementa <see cref="RequerimientosTenantTecConBackend"/> (lectura inversa X-2, sin identidad del
/// Gestor CAE), con el veredicto del Tenant TCE y su motivo de rechazo (callado en salud). Todavía sin información del Centro.
/// </remarks>
public interface IRequerimientosTenantTec
{
    /// <summary>Falso mientras no exista el backend de la lectura: la pantalla avisa en vez de enseñar una lista vacía.</summary>
    bool Disponible { get; }

    Task<IReadOnlyList<RequerimientoTec>> ListarAsync(bool refresco = false, CancellationToken ct = default);
}

/// <summary>Sin backend: la pantalla avisa de que no está disponible. Ya no se registra en ejecución; lo usan las pruebas.</summary>
public sealed class RequerimientosTenantTecSinBackend : IRequerimientosTenantTec
{
    public bool Disponible => false;

    public Task<IReadOnlyList<RequerimientoTec>> ListarAsync(bool refresco = false, CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyList<RequerimientoTec>>([]);
}

public enum ResultadoSubidaTec
{
    /// <summary>El documento se ha guardado y queda «Pendiente de validar».</summary>
    Subido,

    /// <summary>El documento contiene datos de salud: no se acepta ni se guarda.</summary>
    NoAceptadoPorDatosDeSalud,

    /// <summary>El backend de la subida todavía no existe.</summary>
    NoDisponible,

    Error,
}

/// <summary>El servidor abre cada flujo por turno, después de reservar la memoria del conjunto.</summary>
public sealed record ArchivoSubidaTec(string NombreArchivo, long Tamano, Func<CancellationToken, Stream> Abrir);

/// <summary>
/// Un requerimiento y un único Documento, con los archivos en el orden elegido. <paramref name="Original"/> es el que se veía
/// al abrir el formulario: si el Tenant TCE decide mientras tanto, el servidor responde que el original ha cambiado.
/// <paramref name="EsperabaAlta"/> dice que al abrirlo no había ningún original vigente ni que renovar.
/// <paramref name="Emision"/> es obligatoria: sin ella la subida se rechaza y no se guarda nada.
/// <paramref name="ConfirmacionUnion"/> es la de la respuesta que avisó de que lo que se guarda de estos archivos pierde su firma
/// electrónica: solo la lleva el formulario que enseñó ese aviso.
/// <paramref name="DocumentoQueCubre"/> es <see cref="RequerimientoTec.DocumentoQueCubre"/>: nulo si se sube el tipo pedido.
/// </summary>
public sealed record SolicitudSubidaTec(
    Guid RequerimientoId,
    IReadOnlyList<ArchivoSubidaTec> Archivos,
    DateOnly? Emision,
    DateOnly? Vencimiento,
    string? Comentarios,
    OriginalParaCorreccionTec? Original = null,
    bool EsperabaAlta = false,
    string? ConfirmacionUnion = null,
    string? DocumentoQueCubre = null)
{
    public DestinatarioDocumento? DestinoVisto { get; init; }
}

/// <summary>
/// Respuesta de una subida. <paramref name="Mensaje"/> solo acompaña a <see cref="ResultadoSubidaTec.Error"/>: es el motivo
/// claro que da el servidor (requisito que ya no se pide, tipo sin correspondencia...) y la pantalla lo pinta en lugar del
/// error genérico; sin él, el genérico. <paramref name="ListaObsoleta"/> indica que la lista ya no
/// corresponde a lo que hay en el servidor, o no se sabe: hay que volver a leerla antes de repetir la subida.
/// <paramref name="EnFechaEmision"/> indica que el motivo es la fecha de emisión y se pinta junto a ella.
/// Con <paramref name="ConfirmacionUnion"/> no hay fallo: el mensaje avisa de una firma electrónica que no se conserva, y
/// repetir la solicitud con ese valor la confirma. Solo vale para ese requerimiento y esos archivos, en ese orden.
/// <paramref name="SinPermiso"/> indica que el servidor ha denegado la subida por falta de permiso: la pantalla vuelve a leer
/// la lista en ese momento, también con el formulario abierto, sea de ese requerimiento o de otro, y no conserva lo leído antes
/// si la relectura falla. Con <see cref="ResultadoSubidaTec.Subido"/>, el permiso falta desde que se guardó el documento, o no se
/// ha podido comprobar: «Documento subido» sigue a la vista y la lista se vuelve a leer al cerrarlo o al abrir otro requerimiento.
/// </summary>
public sealed record RespuestaSubidaTec(
    ResultadoSubidaTec Resultado, Guid? SiguientePendienteId = null, string? SiguientePendiente = null, string? Mensaje = null,
    bool ListaObsoleta = false, bool EnFechaEmision = false, string? ConfirmacionUnion = null, bool SinPermiso = false);

/// <summary>
/// Subida de un documento a un requerimiento: formatos, conversión a PDF, comprobaciones C0/C1,
/// filtro de datos de salud e historial.
/// </summary>
/// <remarks>
/// En ejecución lo implementa <see cref="SubidaDocumentoTenantTecConBackend"/> (demo Inbound, P2). El resto es de B-20.
/// </remarks>
public interface ISubidaDocumentoTenantTec
{
    bool Disponible { get; }

    Task<RespuestaSubidaTec> SubirAsync(SolicitudSubidaTec solicitud, CancellationToken ct = default);
}

/// <summary>Sin backend: «Subir documento» queda deshabilitado con su motivo. Ya no se registra en ejecución; lo usan las pruebas.</summary>
public sealed class SubidaDocumentoTenantTecSinBackend : ISubidaDocumentoTenantTec
{
    public bool Disponible => false;

    public Task<RespuestaSubidaTec> SubirAsync(SolicitudSubidaTec solicitud, CancellationToken ct = default) =>
        Task.FromResult(new RespuestaSubidaTec(ResultadoSubidaTec.NoDisponible));
}
