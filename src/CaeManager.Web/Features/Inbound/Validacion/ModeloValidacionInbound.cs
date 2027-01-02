using CaeManager.Application.Inbound.ContratosAcceso.EvidenciasInbound;
using CaeManager.Domain.Inbound.EvidenciasInbound;

namespace CaeManager.Web.Features.Inbound.Validacion;

// Modelo de lectura y de peticiones de las dos pantallas de validación del Tenant TCE (Documentos por validar y
// Validación). Los certificados de solo conclusión se validan mediante una transcripción firme. En los demás
// documentos, Validar, Rechazar y Marcar incompleto generan un veredicto que se puede deshacer durante 10 s.

/// <summary>A qué pertenece el documento: la Empresa contratista, uno de sus Trabajadores o uno de sus vehículos.</summary>
public enum EntidadValidable
{
    Empresa,
    Trabajador,
    Vehiculo
}

/// <summary>Resultado de la lectura con IA (validación previa) de un dato o del documento entero.</summary>
public enum ResultadoLectura
{
    Correcto,
    SinDetectar,
    ConError
}

/// <summary>Tiempo desde la subida del original, para el filtro de antigüedad.</summary>
public enum TramoAntiguedad
{
    MenosDe24h,
    UnoATresDias,
    MasDeTresDias
}

/// <summary>Cómo agrupa la cola la pantalla «Documentos por validar».</summary>
public enum AgrupacionCola
{
    Requerimiento,
    EmpresaContratista,
    Centro,
    Entidad,
    SinAgrupar
}

/// <summary>Estado de vigencia del documento a validar, con el mismo vocabulario que Outbound.</summary>
public enum EstadoVigenciaValidacion
{
    Vigente,
    Proximo,
    Urgente,
    Vencido
}

/// <summary>Veredicto del Gestor CAE sobre un documento.</summary>
public enum VeredictoValidacion
{
    Validado,
    Rechazado,
    Incompleto
}

/// <summary>
/// Una fila de la cola. <paramref name="ExclusionLote"/> la dice el servidor (B-27: tipos que nunca se validan en lote,
/// como la aptitud médica, los trabajos de riesgo especial o la maquinaria); sin valor, la fila entra en lote si su
/// lectura es «Todo correcto».
/// </summary>
public sealed record DocumentoPorValidar(
    Guid Id,
    string Requerimiento,
    EntidadValidable Entidad,
    string Titular,
    string Identificador,
    string EmpresaContratista,
    string RolEmpresaContratista,
    IReadOnlyList<string> Centros,
    DateTime SubidoUtc,
    DateOnly Emision,
    DateOnly? Vencimiento,
    ResultadoLectura Lectura,
    int DatosAfectados,
    string? ExclusionLote = null,
    bool Propio = false)
{
    /// <summary>Sustituye a un documento ya validado del mismo requerimiento, que cuenta mientras siga vigente.</summary>
    public bool EsNuevaVersion { get; init; }

    /// <summary>Hay otra subida posterior aún pendiente del mismo Trabajador y requisito en el contrato de acceso.</summary>
    internal bool HayOtraMasReciente { get; init; }
    internal bool ValidacionDescartada { get; init; }

    /// <summary>Identificadores para acotar la cola a un Trabajador en un Centro; no se pintan.</summary>
    public Guid ContratoAccesoId { get; init; }

    public Guid? TrabajadorId { get; init; }
}

public sealed record ConsultaCola(
    int Numero = 1,
    int Tamano = 20,
    FiltrosCola? Filtros = null,
    AgrupacionCola Agrupacion = AgrupacionCola.SinAgrupar,
    Guid? Localizar = null,
    Guid? DocumentoAbierto = null);

/// <summary>Una página y los agregados de la última lectura autorizada.</summary>
public sealed record ColaValidacion(
    IReadOnlyList<DocumentoPorValidar> Documentos,
    int HechosHoy,
    int TopeLote,
    int MuestraUnoDeCada)
{
    // Solo en el servidor, durante la vida de la pantalla. Los filtros no vuelven a listar los originales.
    internal ColaValidacion? LecturaAutorizada { get; init; }

    internal DocumentoPorValidar? Resumen(Guid id) =>
        (LecturaAutorizada ?? this).Documentos.FirstOrDefault(d => d.Id == id);

    public int Numero { get; init; }
    public int TotalPaginas { get; init; }
    public IReadOnlyList<Guid> Ids { get; init; } = [];
    public IReadOnlyList<Guid>? IdsSinFiltroDelSelector { get; init; }
    public IReadOnlyDictionary<string, Guid[]> Grupos { get; init; } = new Dictionary<string, Guid[]>();
    public IReadOnlyDictionary<string, int> RecuentosTramo { get; init; } = new Dictionary<string, int>();
    public IReadOnlyList<string> Requerimientos { get; init; } = [];
    public IReadOnlyList<string> Empresas { get; init; } = [];
    public IReadOnlyList<string> Centros { get; init; } = [];
    public DateTimeOffset Ahora { get; init; }
}

/// <summary>Un dato leído en el documento: dónde está en la página, como fracción de la página (0 a 1).</summary>
public sealed record CajaDato(string Campo, int Pagina, double X, double Y, double Ancho, double Alto, ResultadoLectura Resultado, string? Nota);

public sealed record PaginaDocumento(string UrlImagen, string Alt, IReadOnlyList<CajaDato> Cajas);

/// <summary>Lo que pone el documento frente a la ficha en TALVEG, para el titular y su identificador.</summary>
public sealed record DatoAVerificar(
    string Campo,
    string Etiqueta,
    string ValorFicha,
    string? ValorDocumento,
    ResultadoLectura Resultado,
    string? Nota,
    int? Pagina);

/// <summary>Un chequeo de la validación previa (tipo, titular, identificador, emisión, vigencia, firma y sello).</summary>
public sealed record ChequeoLectura(string Campo, string Etiqueta, ResultadoLectura Resultado, string? Detalle, int? Pagina);

/// <summary>El criterio de aceptación del requerimiento (configuración del Tenant TCE) y los datos que lee la IA.</summary>
/// <param name="SinEscribir">El requerimiento existe y nadie ha escrito su criterio, que no es lo mismo que no poder leerlo.</param>
public sealed record CriterioAceptacion(string Texto, IReadOnlyList<string> CamposLeidos, bool SinEscribir = false);

public sealed record VersionAnterior(
    Guid Id,
    DateTime FechaUtc,
    string Estado,
    string Por,
    string? Motivo,
    DateOnly? Emision,
    string UrlArchivo,
    IReadOnlyList<PaginaDocumento> Paginas);

/// <summary>Otro Centro del mismo Cliente donde el mismo documento también cuenta.</summary>
public sealed record DestinoValidacion(Guid Id, string Centro, string Ahora);

/// <summary>La propuesta de la IA antes del veredicto (R-1). Sin ella, <see cref="DocumentoAValidar.NotaSinPropuesta"/> dice por qué.</summary>
public sealed record PropuestaIa(string Texto, IReadOnlyList<ChequeoLectura> Chequeos);

/// <summary>El documento abierto en la pantalla de validación, con todo lo que se ve a su alrededor.</summary>
public sealed record DocumentoAValidar(
    Guid Id,
    string Requerimiento,
    EntidadValidable Entidad,
    string Titular,
    string Identificador,
    string EmpresaContratista,
    string RolEmpresaContratista,
    string CifEmpresaContratista,
    IReadOnlyList<string> Centros,
    DateTime SubidoUtc,
    string Origen,
    string Requisito,
    string NombreArchivo,
    string UrlDescarga,
    IReadOnlyList<PaginaDocumento> Paginas,
    IReadOnlyList<DatoAVerificar> DatosAVerificar,
    IReadOnlyList<ChequeoLectura> Chequeos,
    CriterioAceptacion Criterio,
    DateOnly? Emision,
    DateOnly? Vencimiento,
    int? VigenciaMeses,
    EstadoVigenciaValidacion Vigencia,
    // Null: no se ha leído el historial. Lista vacía: se ha leído y no hay versiones anteriores.
    IReadOnlyList<VersionAnterior>? Anteriores,
    IReadOnlyList<DestinoValidacion> Destinos,
    PropuestaIa? Propuesta,
    string? NotaSinPropuesta,
    string MotivoRechazoSugerido,
    string FaltaSugerida,
    string ExplicacionSugerida,
    bool Propio,
    bool SoloConclusionAptitud = false)
{
    [System.Text.Json.Serialization.JsonIgnore]
    public NumeroIdentidadVisto? IdentidadVista { get; init; }

    public bool DevolucionAbierta { get; init; }

    /// <inheritdoc cref="DocumentoPorValidar.EsNuevaVersion"/>
    public bool EsNuevaVersion { get; init; }
    public Guid? ContratoAccesoId { get; init; }
    public IReadOnlyList<RevisionAnterior> RevisionesAnteriores { get; init; } = [];
}

public sealed record RevisionAnterior(DateOnly Emision, RevisionValidacionInbound Revision);

/// <param name="HuellaConclusion">La huella del archivo descargado cuando se eligió <paramref name="Conclusion"/>.</param>
/// <param name="HuellaVista">La del archivo entregado que conocía la pantalla al decidir. Sin ella no se registra. No se usa en un certificado.</param>
public sealed record SolicitudValidar(Guid Id, DateOnly? Emision, DateOnly? Vencimiento, bool ConfirmadoConErrores,
    IReadOnlyList<Guid> DestinosAdicionales, ConclusionAptitud? Conclusion = null, string? HuellaConclusion = null,
    string? HuellaVista = null)
{
    [System.Text.Json.Serialization.JsonIgnore]
    public NumeroIdentidadVisto? IdentidadVista { get; init; }

    public RevisionValidacionInbound Revision { get; init; }
}

/// <summary>Devuelve a la Empresa contratista un certificado de aptitud con las fechas mal puestas, con un motivo fijo.</summary>
/// <param name="HuellaVista">La huella del archivo descargado cuando se eligió <paramref name="Motivo"/>.</param>
/// <param name="DeclaraQueNoDiceNoApto">Quien devuelve ha leído el certificado y no dice «No apto». El que lo dice se registra.</param>
public sealed record SolicitudDevolverCertificado(Guid Id, MotivoDevolucionCertificado Motivo, DateOnly? Emision, DateOnly? Vencimiento,
    string? HuellaVista, bool DeclaraQueNoDiceNoApto)
{
    public RevisionValidacionInbound Revision { get; init; }
}

/// <inheritdoc cref="SolicitudValidar"/>
public sealed record SolicitudRechazar(Guid Id, string Motivo, string Explicacion, DateOnly? Emision, DateOnly? Vencimiento,
    string? HuellaVista = null)
{
    public RevisionValidacionInbound Revision { get; init; }
}

/// <inheritdoc cref="SolicitudValidar"/>
public sealed record SolicitudMarcarIncompleto(Guid Id, string Falta, string Explicacion, DateOnly? Emision, DateOnly? Vencimiento,
    string? HuellaVista = null)
{
    public RevisionValidacionInbound Revision { get; init; }
    internal static readonly (string Valor, string Etiqueta)[] Faltas =
    [
        ("Falta una página", "FaltaPagina"),
        ("Falta la firma o el sello", "FaltaFirma"),
        ("Falta un anexo", "FaltaAnexo"),
        ("Falta la otra cara", "FaltaCara"),
        ("Otro", "Otro"),
    ];

    internal static string? EtiquetaDe(string falta) => Faltas.FirstOrDefault(f => f.Valor == falta).Etiqueta;
}

/// <summary>
/// Un veredicto registrado, que se aplica al terminar el plazo de Deshacer (B-22); el aviso a la Empresa contratista es de
/// B-31. Sin <paramref name="Deshacible"/> (certificados de solo conclusión) el veredicto ya es firme: la pantalla no ofrece
/// Deshacer. Con <paramref name="SeAplicaSolo"/>, el servidor lo aplica aunque se cierre la validación.
/// </summary>
public sealed record VeredictoRegistrado(Guid VeredictoId, VeredictoValidacion Veredicto, bool Deshacible = true, bool SeAplicaSolo = false)
{
    public DateTimeOffset? EfectivoDesdeUtc { get; init; }
}

/// <summary>En qué quedó un veredicto al vencer su plazo de Deshacer, leído del servidor.</summary>
public enum AplicacionVeredicto
{
    /// <summary>No se ha podido leer: no se afirma nada.</summary>
    SinComprobar,
    Aplicado,
    Pendiente,
    Descartado
}

public sealed record LoteRegistrado(Guid LoteId, int Documentos, int ParaRevision);

/// <summary>
/// Respuesta del servicio. «No disponible» no es un error: es la acción sin backend (o apagada por su opción), que no
/// pinta datos ni inventa ninguno. <see cref="Mensaje"/> lleva el motivo cuando el servidor rechaza una petición.
/// </summary>
public sealed record RespuestaValidacion<T>(bool Disponible, T? Valor, string? Mensaje = null)
{
    public static RespuestaValidacion<T> NoDisponible { get; } = new(false, default);

    public static RespuestaValidacion<T> Correcta(T valor) => new(true, valor);

    public static RespuestaValidacion<T> Rechazada(string mensaje) => new(true, default, mensaje);

    public bool EsConflicto { get; init; }

    /// <summary>El archivo no es el que se descargó al elegir la conclusión: hay que volver a elegirla.</summary>
    public bool RepetirConclusion { get; init; }

    public bool Aceptada => Disponible && Mensaje is null && Valor is not null;
}
