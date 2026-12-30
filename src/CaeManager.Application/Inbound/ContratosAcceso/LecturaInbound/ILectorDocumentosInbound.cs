using CaeManager.Application.Inbound.ContratosAcceso.EvidenciasInbound;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Inbound.Requisitos;

namespace CaeManager.Application.Inbound.ContratosAcceso.LecturaInbound;

/// <summary>
/// Lectura entre Tenants de Inbound M1 (PR 3): lo que el Tenant activo, el del Cliente empresarial, puede leer de los
/// Documentos originales del Tenant de la Empresa contratista por un contrato de acceso suyo. La implementación llama a
/// las funciones <c>SECURITY DEFINER</c> <c>app_inbound_*</c> de la base, que son las que garantizan las dos mitades del
/// apretón de manos: el contrato es del Tenant lector del contexto firmado, pasa el gate D10 (Activo o Finalizado y vigente
/// hoy) y tiene una participación vigente vinculada con el Tenant de la Empresa contratista (IN-44, parte 2b3); y ese
/// Tenant tiene un consentimiento de lectura vigente,
/// ninguna revocación vigente para este Tenant lector y una confirmación vigente del par en Confirmado (B-09a2). Los
/// Documentos de la Empresa propia salen con eso; los de un Trabajador, solo si el Tenant de la Empresa contratista lo
/// asignó a este contrato y a su Centro, la asignación no está retirada y este Tenant lector la confirmó (Confirmada; una
/// pendiente o rechazada no da lectura). La autorización M1 ya no da lectura. Además, el
/// gate comercial DN-7: el Tenant lector, como Tenant beneficiario, tiene un Producto Contratado de la línea Inbound
/// vigente; sin él no hay lectura (vacío o null). El Tenant lector y el usuario salen del contexto firmado de la conexión,
/// nunca de un parámetro.
///
/// <para>
/// <b>La función no sustituye a la cartera.</b> Quien llama decide antes la autoridad del usuario dentro de su Tenant
/// (rol y cartera sobre el Cliente empresarial del contrato, <see cref="LecturaInboundAutoridad"/>); la función garantiza el
/// Tenant, el contrato y la autorización. Sin contexto firmado la base responde 42501 (excepción), que es distinto de
/// «sin autorización» (vacío o null): un lector vacío en silencio podría alimentar una baja por ausencia. Por lo mismo,
/// si el propietario de la función no evita la RLS, la base lanza una excepción en vez de devolver vacío.
/// </para>
///
/// <para>
/// Cada listado y cada apertura que dan lectura dejan una fila en <c>AccesosLecturaInbound</c> del Tenant de la Empresa
/// contratista, escrita por la propia función. Las dos sobrecargas de <c>DocumentosAutorizadosAsync</c> y
/// <see cref="ArchivoAutorizadoAsync"/> lanzan <see cref="InvalidOperationException"/> si se llaman dentro de una
/// transacción (de EF o ambiental): un rollback del llamante borraría la traza de una lectura que sí se dio.
/// </para>
///
/// <para>
/// Solo la consumen los handlers de <c>ObtenerLecturaInboundQueries</c> (el archivo pedido desde la cola de validación
/// incluido, <c>ObtenerArchivoParaValidarInboundQueryHandler</c>), <c>ObtenerColaValidacionInboundQueryHandler</c>,
/// <c>RegistrarEvidenciaInboundCommandHandler</c> y <c>CerrarVeredictoInboundCommandHandler</c>. Registrar y revalidar también listan mediante
/// <c>ISerializacionFechasDocumentoOriginal</c>, en autocommit, antes de bloquear la fila del Documento original en
/// la transacción del veredicto. Los handlers deciden la Asignación de Cartera antes de cada lectura
/// (<c>ConsumidoresDelLectorInboundAcotadosTests</c>).
/// </para>
/// </summary>
public interface ILectorDocumentosInbound
{
    /// <summary>
    /// El amparo de la lectura de este contrato, para saber si se puede validar: desde B-09a2, el consentimiento vigente del
    /// Tenant de la Empresa contratista, del que el Tenant lector no recibe ni el id ni la fecha. Null si no se cumple
    /// alguna de las condiciones de la lectura descritas arriba o el Tenant lector no tiene la línea Inbound vigente
    /// (DN-7). No deja traza: no lee ningún Documento.
    /// </summary>
    Task<AutorizacionInboundDto?> AutorizacionDelContratoAsync(Guid contratoAccesoId, CancellationToken cancellationToken = default);

    /// <summary>Metadatos de los Documentos autorizados, sin referencia de archivo. Vacío si no hay autorización aplicable.</summary>
    Task<IReadOnlyList<DocumentoInboundDto>> DocumentosAutorizadosAsync(Guid contratoAccesoId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Para los contratos que ya pasaron la comprobación de cartera, comprueba la autorización vigente una vez por
    /// contrato distinto. La función documental vuelve a comprobarla al listar. Solo se devuelven claves con originales,
    /// en el mismo orden por contrato que en la lectura individual. Cada lectura concedida y entregada deja una traza
    /// Listado en el Tenant propietario, incluso sin originales o sin pendientes. Si falla cualquier lote documental, no se entrega ningún listado y PostgreSQL revierte todas sus trazas, sin confirmaciones parciales.
    /// </summary>
    Task<IReadOnlyDictionary<Guid, IReadOnlyList<DocumentoInboundDto>>> DocumentosAutorizadosAsync(
        IReadOnlyCollection<Guid> contratoAccesoIds, CancellationToken cancellationToken = default);

    /// <summary>Para la edición general, cada original tiene una fila sin vínculo y otra por cada
    /// evidencia aceptada del Tenant TCE que lo precede en la cadena de sustitución acreditada.</summary>
    Task<IReadOnlyDictionary<Guid, IReadOnlyList<DocumentoInboundDto>>> DocumentosAutorizadosAsync(
        IReadOnlyCollection<Guid> contratoAccesoIds, bool conCadenaCompleta, CancellationToken cancellationToken) =>
        throw new NotSupportedException("Esta lectura no acredita la cadena completa de sustituciones.");

    /// <summary>
    /// La referencia del archivo de un Documento autorizado. Null si el Documento no está en el alcance de una autorización
    /// aplicable; un <see cref="ArchivoInboundDto"/> con <see cref="ArchivoInboundDto.ArchivoUrl"/> null si lo está pero no
    /// tiene archivo.
    /// </summary>
    Task<ArchivoInboundDto?> ArchivoAutorizadoAsync(Guid contratoAccesoId, Guid documentoId, CancellationToken cancellationToken = default);

    /// <summary>Apertura X-1 con señales para el cotejo ciego. Solo tras verificar la cartera y ambas capacidades.</summary>
    Task<(ArchivoInboundDto Archivo, LecturaOficialSombra? Lectura)?> AperturaSombraAsync(
        Guid contratoAccesoId, Guid documentoId, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("El lector no admite cotejo en sombra.");
}

/// <param name="AutorizacionId">
/// Desde B-09a2, el id del contrato de acceso del Tenant lector: el consentimiento que ampara la lectura es un dato del
/// Tenant de la Empresa contratista y su id no sale de él (queda en la traza de ese Tenant).
/// </param>
/// <param name="VigenciaDesde">Desde B-09a2, la fecha de inicio del contrato de acceso, no la del consentimiento.</param>
/// <param name="VigenciaHasta">Siempre null desde B-09a2: el consentimiento no caduca, se revoca.</param>
/// <param name="Revocada">Siempre false: un consentimiento revocado no devuelve fila.</param>
/// <param name="VigenteHoy">Siempre true cuando hay fila: la base la devuelve solo si la lectura se da hoy.</param>
/// <param name="IncluyeDocumentosEmpresa">Siempre true: los Documentos de la Empresa propia salen con el consentimiento.</param>
/// <param name="Trabajadores">
/// Trabajadores con asignación vigente a este contrato y a su Centro que no están eliminados ni anonimizados: los que se
/// pueden leer.
/// </param>
public record AutorizacionInboundDto(
    Guid AutorizacionId,
    DateOnly VigenciaDesde,
    DateOnly? VigenciaHasta,
    bool Revocada,
    bool VigenteHoy,
    bool IncluyeDocumentosEmpresa,
    int Trabajadores);

/// <summary>Un Documento original del Tenant de la Empresa contratista. Sin <c>ArchivoUrl</c> a propósito.</summary>
/// <param name="SoloConclusionAptitud">
/// El tipo del original, en el catálogo del Tenant de la Empresa contratista, es de «solo conclusión de aptitud» (el único
/// tipo de salud que la lectura deja pasar): su evidencia lleva la conclusión transcrita además de la copia.
/// </param>
/// <param name="TrabajadorId">Null en un Documento de la Empresa propia del Tenant de la Empresa contratista.</param>
/// <param name="SubidoPorQuienLee">
/// D-12: quien lee (el usuario del contexto firmado, que hoy es a la vez el usuario efectivo y el Actor real) subió esta
/// versión del Documento: coincide con su <c>SubidoPorUsuarioId</c> o con su <c>SubidoPorActorRealUsuarioId</c> (D-12.2).
/// Falso si la versión no tiene autor registrado (D-12.1). Lo calcula la función en la base; el identificador del autor
/// no sale del Tenant propietario.
/// </param>
/// <param name="SubidoUtc">Instante de creación de esta versión del Documento en el Tenant propietario.</param>
public record DocumentoInboundDto(
    Guid DocumentoId,
    Guid? TrabajadorId,
    string? TrabajadorNombre,
    string? TrabajadorApellidos,
    string? TrabajadorDni,
    string TipoDocumentoNombre,
    DateOnly FechaEmision,
    DateOnly? FechaVencimiento,
    EstadoVigenciaDocumento EstadoVigencia,
    bool SoloConclusionAptitud,
    bool SubidoPorQuienLee,
    DateTime SubidoUtc)
{
    /// <summary>Ámbito del original autorizado. Nunca incluye identificadores del destinatario.</summary>
    public AmbitoDocumentoRequisito AmbitoOriginal { get; init; } = AmbitoDocumentoRequisito.GeneralTec;

    /// <summary>CA-18. Solo la evidencia propia del Tenant TCE vinculada por una cadena de sustitución acreditada.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public Guid? EvidenciaAnteriorId { get; init; }
}

/// <summary>
/// La apertura de un Documento original autorizado, tal como la devuelve <c>app_inbound_archivo_autorizado</c>. Es la única
/// entrada de <c>IAlmacenOriginalesInbound.AbrirOriginalAsync</c>: el Tenant y la referencia viajan juntos desde la base,
/// nunca como un par libre que quien llama pudiera componer.
/// </summary>
/// <param name="TenantPropietarioId">
/// El Tenant propietario del original, el de la Empresa contratista del contrato (<c>v_aut.tenant_contratista</c> de la
/// función): la carpeta y la clave con las que se abre el binario.
/// </param>
/// <param name="SoloConclusionAptitud">
/// El tipo del original es de «solo conclusión de aptitud» en el catálogo de su Tenant propietario, leído en la misma
/// sentencia que da la apertura. El registro de evidencia lo compara con la marca del listado y, si no coinciden, no
/// copia el binario.
/// </param>
public record ArchivoInboundDto(Guid DocumentoId, Guid TenantPropietarioId, string? ArchivoUrl, bool SoloConclusionAptitud);
