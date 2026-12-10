using System.Security.Cryptography;
using CaeManager.Application.Common;
using CaeManager.Application.Common.Archivos;
using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.InformacionCentro;

namespace CaeManager.Application.Inbound.InformacionCentro;

/// <summary>
/// Lectura de la Información del Centro del Tenant TCE desde su propio Tenant (B-29): documentos, versiones y acuses, los
/// tres con el Tenant TCE como Tenant propietario, con el filtro de Tenant y la RLS del DbSet.
/// </summary>
public interface IInformacionCentroQueryContext
{
    IQueryable<DocumentoInformacionCentro> DocumentosInformacionCentro { get; }
    IQueryable<VersionInformacionCentro> VersionesInformacionCentro { get; }
    IQueryable<AcuseInformacionCentro> AcusesInformacionCentro { get; }
}

/// <summary>
/// Lectura y acuse entre Tenants de la Información del Centro desde el Tenant TEC del contexto firmado (B-29), por las
/// funciones <c>SECURITY DEFINER</c> de la migración <c>AnadeInformacionCentroConAcuse</c>. No recibe ningún Tenant: el
/// Tenant TEC, el usuario y el Tenant de origen de un Operador CAE externo los pone el contexto firmado. El alcance lo
/// decide la base: Centro no dado de baja y un contrato de acceso del Tenant TCE en ese Centro con la lectura efectiva de hoy
/// del Tenant TEC (Participación vigente).
/// </summary>
public interface ILectorInformacionCentroTec
{
    /// <summary>La versión publicada de cada documento al alcance del Tenant TEC, con su propio acuse si lo dio.</summary>
    Task<IReadOnlyList<InformacionCentroTecFilaDto>> ListarAsync(CancellationToken cancellationToken = default);

    /// <summary>La referencia del PDF de una versión publicada al alcance, o null (no existe, sustituida o fuera de alcance).</summary>
    Task<ArchivoInformacionCentroDto?> ArchivoAsync(Guid versionId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Acusa la versión publicada (idempotente: un segundo acuse devuelve el primero). Falla con
    /// <see cref="InformacionCentroErrores.VersionNoEncontrada"/> si la versión no existe, está sustituida o no está al
    /// alcance, y con <see cref="InformacionCentroErrores.FaltaFirmante"/> si la modalidad es Firmado sin nombre o cargo.
    /// </summary>
    Task<Result<Guid>> AcusarAsync(Guid versionId, string? firmanteNombre, string? firmanteCargo, CancellationToken cancellationToken = default);
}

/// <summary>Una fila de <c>app_inbound_tec_informacion_centro()</c>, sin la referencia del archivo.</summary>
public sealed record InformacionCentroTecFilaDto(
    Guid DocumentoId,
    Guid VersionId,
    Guid TenantPropietarioId,
    Guid CentroId,
    string Centro,
    string Nombre,
    TipoInformacionCentro Tipo,
    ModalidadAcuseInformacion Modalidad,
    int Numero,
    DateTime PublicadaEnUtc,
    DateOnly PlazoAcuseHasta,
    string HuellaSha256,
    DateTime? AcusadoEnUtc,
    string? FirmanteNombre,
    string? FirmanteCargo);

/// <summary>
/// Lo que devuelve <c>app_inbound_tec_archivo_informacion_centro(p_version)</c>: el Tenant propietario lo toma la función de
/// la fila de la versión, nunca del usuario, y la referencia es de la carpeta de ese Tenant (CHECK
/// <c>CK_VersionesInformacionCentro_ArchivoDelTenant</c>). Es la única entrada de
/// <see cref="IAlmacenInformacionCentroInbound.AbrirAsync"/>.
/// </summary>
public sealed record ArchivoInformacionCentroDto(Guid TenantPropietarioId, string ArchivoUrl, string NombreArchivo, string HuellaSha256);

/// <summary>
/// Apertura del PDF de la Información del Centro del Tenant TCE desde la petición del Tenant TEC (B-29, opción (a) de
/// Chris del 2026-12-09, «Puerta revisada (a)»). La implementa el mismo adaptador del módulo Inbound que abre los originales
/// (<c>AdaptadorAlmacenOriginalesInbound</c>), sobre la lectura entre Tenants del almacén del Núcleo, que solo ese adaptador
/// consume. Solo la consume <see cref="DescargarInformacionCentroTecQueryHandler"/>, que antes pide la capacidad del Tenant
/// TEC y la referencia a la función definer (<c>ConsumidoresDeLaInformacionCentroTecTests</c>).
/// </summary>
public interface IAlmacenInformacionCentroInbound
{
    /// <summary>
    /// El contenido descifrado con la clave del Tenant TCE de la versión. <see cref="FileNotFoundException"/> si el Tenant
    /// está vacío, si la referencia no es de su carpeta (<see cref="ClavesDeAlmacen.EsDeLaCarpetaDelTenant"/>) o si no existe.
    /// </summary>
    Task<Stream> AbrirAsync(ArchivoInformacionCentroDto archivo, CancellationToken cancellationToken = default);
}

/// <summary>El PDF de una versión, leído entero y con su huella comprobada.</summary>
public sealed record ArchivoInformacionCentroDescargado(byte[] Contenido, string NombreArchivo, string TipoMime);

public static class InformacionCentroErrores
{
    public static readonly Error CentroNoEncontrado = Error.Crear(
        "InformacionCentro.CentroNoEncontrado", "No encontramos este centro.");

    public static readonly Error DocumentoNoEncontrado = Error.Crear(
        "InformacionCentro.DocumentoNoEncontrado", "No encontramos este documento de información del centro.");

    public static readonly Error ArchivoNoValido = Error.Crear(
        "InformacionCentro.ArchivoNoValido", ValidadorFirmaArchivo.MensajeDocumentoNoValido);

    public static readonly Error VersionNoEncontrada = Error.Crear(
        "InformacionCentro.VersionNoEncontrada", "Esta versión ya no está vigente. Vuelve a cargar la lista.");

    public static readonly Error FaltaFirmante = Error.Crear(
        "InformacionCentro.FaltaFirmante", "Para firmar, indica el nombre y el cargo de quien firma.");
}

/// <summary>
/// Reglas del PDF que publica el Tenant TCE (B-29). La referencia y el nombre llegan del cliente (OWASP ASVS 4.0.3
/// V12.1/V12.2 y API Top 10 API1): solo PDF, con la firma del contenido almacenado, y de la carpeta del Tenant propietario del
/// Centro, que sale del Centro y no del contexto de quien opera. La huella SHA-256 se calcula aquí, del contenido
/// almacenado, nunca se recibe.
/// </summary>
public static class ArchivosInformacionCentro
{
    public const string TipoMime = "application/pdf";

    public static bool EsPdf(string referencia) =>
        Path.GetExtension(referencia).Equals(".pdf", StringComparison.OrdinalIgnoreCase);

    /// <summary>La huella del archivo almacenado si es un PDF válido de la carpeta del Tenant; null en cualquier otro caso.</summary>
    public static async Task<string?> HuellaSiEsValidoAsync(
        string archivoUrl, string nombreArchivo, Guid tenantPropietarioId, IVerificadorArchivoAlmacenado verificador,
        IFileStorageService almacen, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(archivoUrl) || string.IsNullOrWhiteSpace(nombreArchivo)
            || !EsPdf(archivoUrl) || !EsPdf(nombreArchivo)
            || tenantPropietarioId == Guid.Empty || !ClavesDeAlmacen.EsDeLaCarpetaDelTenant(archivoUrl, tenantPropietarioId)
            || !await verificador.EsDocumentoValidoAsync(archivoUrl, cancellationToken))
            return null;

        try
        {
            await using var flujo = await almacen.AbrirAsync(archivoUrl, cancellationToken);
            return Convert.ToHexString(await SHA256.HashDataAsync(flujo, cancellationToken)).ToLowerInvariant();
        }
        catch (FileNotFoundException)
        {
            return null;
        }
    }
}
