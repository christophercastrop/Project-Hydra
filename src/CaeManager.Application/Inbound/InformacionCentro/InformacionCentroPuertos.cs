using System.Security.Cryptography;
using CaeManager.Application.Common;
using CaeManager.Application.Common.Archivos;
using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.InformacionCentro;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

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
    /// está vacío, si la referencia no es de su carpeta (<see cref="ClavesDeAlmacen.EsDeLaCarpetaDelTenant"/>) o si no existe. Sin
    /// la carpeta o sin permiso, los demás fallos de <see cref="AperturaDeArchivo.NoLlegoAAbrirse"/>.
    /// </summary>
    Task<Stream> AbrirAsync(ArchivoInformacionCentroDto archivo, CancellationToken cancellationToken = default);
}

/// <summary>
/// El PDF de una versión, con su huella comprobada. <see cref="Contenido"/> es el flujo que abrió el almacén, al principio y
/// sin copiar: conserva la reserva del presupuesto de memoria de documentos hasta que quien lo sirve lo cierra (revisión
/// Codex de la #435). Quien recibe este objeto lo cierra siempre, también si no llega a servirlo.
/// </summary>
public sealed record ArchivoInformacionCentroDescargado(Stream Contenido, string NombreArchivo, string TipoMime)
    : IDisposable, IAsyncDisposable
{
    public void Dispose() => Contenido.Dispose();

    public ValueTask DisposeAsync() => Contenido.DisposeAsync();
}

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
/// Reglas del PDF que publica el Tenant TCE (B-29; OWASP ASVS 4.0.3 V12.1/V12.2): solo PDF por su contenido y su nombre,
/// con el tope de <see cref="LimitesArchivoSubido"/>. El PDF llega con la publicación y se guarda aquí en una clave nueva de
/// la carpeta del Tenant propietario del Centro, que sale del Centro y no del contexto de quien opera: la publicación no
/// recibe nunca una referencia, así que no puede vincular un archivo ya almacenado para otro Centro u otro módulo (revisión
/// Codex de la #435). La huella SHA-256 se calcula aquí, del mismo contenido que se guarda, nunca se recibe.
/// </summary>
public static class ArchivosInformacionCentro
{
    public const string TipoMime = "application/pdf";

    public static bool EsPdf(string referencia) =>
        Path.GetExtension(referencia).Equals(".pdf", StringComparison.OrdinalIgnoreCase);

    public static string Huella(byte[] contenido) => Convert.ToHexString(SHA256.HashData(contenido)).ToLowerInvariant();

    /// <summary>
    /// Guarda el PDF en una clave nueva y devuelve lo que se publica; null, sin guardar nada, si no es un PDF válido. Si la
    /// clave que devuelve el almacén no fuera de la carpeta del Tenant propietario del Centro (el Tenant activo no es el del
    /// Centro), la borra y devuelve null. Quien llama retiene <paramref name="contenido"/> con su propia reserva del presupuesto
    /// de memoria; aquí esa misma reserva crece hasta cubrir el cifrado (<see cref="FlujoConReservaDeGuardado.Prestar"/>) y se
    /// presta al almacén hasta terminar la escritura; con éxito o sin él, vuelve a cubrir solo el PDF antes de salir de aquí.
    /// Quien llama la sigue reteniendo y la devuelve él.
    /// </summary>
    /// <exception cref="PresupuestoMemoriaAgotadoException">Sin hueco ahora para el cifrado: no se guarda nada.</exception>
    public static async Task<VersionInformacionCentro.ArchivoPublicado?> GuardarSiEsValidoAsync(
        byte[] contenido, string nombreArchivo, Guid tenantPropietarioId, IFileStorageService almacen,
        ReservaMemoriaDocumentos reservaGuardado, CancellationToken cancellationToken)
    {
        if (contenido is null || contenido.Length == 0 || contenido.Length > LimitesArchivoSubido.TamanoMaximoBytes
            || string.IsNullOrWhiteSpace(nombreArchivo) || !EsPdf(nombreArchivo)
            || tenantPropietarioId == Guid.Empty || !ValidadorFirmaArchivo.EsDocumentoValido(contenido, nombreArchivo))
            return null;

        var nombre = nombreArchivo.Trim();
        string clave;
        using (var flujo = FlujoConReservaDeGuardado.Prestar(contenido, reservaGuardado))
        {
            try
            {
                clave = await almacen.GuardarAsync(flujo, nombre, cancellationToken);
            }
            finally
            {
                // El suplemento del cifrado se devuelve al terminar la escritura, no al terminar el Command (Codex, #534
                // ronda 1): mientras se confirma en base de datos solo se retiene el PDF, que sigue siendo de quien llama.
                reservaGuardado.ReducirA(contenido.LongLength);
            }
        }

        if (!EsPdf(clave) || !ClavesDeAlmacen.EsDeLaCarpetaDelTenant(clave, tenantPropietarioId))
        {
            await almacen.EliminarAsync(clave, CancellationToken.None);
            return null;
        }

        return new VersionInformacionCentro.ArchivoPublicado(clave, nombre, Huella(contenido));
    }

    /// <summary>
    /// Confirma el alta de la versión <paramref name="versionId"/>, que lleva <paramref name="archivo"/>. Ante una
    /// <see cref="DbUpdateException"/> (también la de concurrencia) borra el PDF recién guardado y relanza, pero solo si la
    /// versión no está guardada en la base: con <c>EnableRetryOnFailure</c>, un COMMIT confirmado cuya respuesta se perdió se
    /// reintenta, y el reintento falla por la clave o el token que el primero ya escribió (revisión Codex de la #543). Si la
    /// versión está guardada, o no se puede comprobar (la conexión no ve el Centro <paramref name="centroId"/>, o la consulta
    /// falla), el PDF no se toca. La excepción se relanza igualmente, aunque la versión esté publicada: quien publica ve un
    /// conflicto o un error y, al recargar, su versión. Responder éxito exigiría descartar desde aquí el lote fallido del
    /// contexto del circuito, y es un caso raro que queda en el registro. Cualquier otra excepción, por ejemplo la de restaurar
    /// el contexto RLS después del COMMIT, un corte durante el COMMIT o una cancelación, puede llegar con el alta ya
    /// confirmada: el PDF tampoco se toca, porque un huérfano es inocuo y una versión publicada sin archivo no se puede
    /// descargar ni acusar con evidencia (revisión de la #435).
    /// <para>
    /// La cancelación se atiende antes del alta, con el PDF borrado, y el alta se guarda sin token: una cancelación ya no
    /// puede dejar el resultado del COMMIT en duda ni un PDF huérfano (segunda revisión Codex de la #435). Solo un corte real
    /// durante el COMMIT deja un huérfano, inocuo.
    /// </para>
    /// </summary>
    public static async Task GuardarOBorrarAsync(
        IUnitOfWork unitOfWork, IDocumentoInformacionCentroRepository repositorio, Guid versionId, Guid centroId,
        IFileStorageService almacen, VersionInformacionCentro.ArchivoPublicado archivo, ILogger logger,
        CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested)
        {
            await BorrarSinPropagarAsync(almacen, archivo, logger, "cancelación");
            cancellationToken.ThrowIfCancellationRequested();
        }

        try
        {
            await unitOfWork.SaveChangesAsync(CancellationToken.None);
        }
        catch (DbUpdateException ex)
        {
            if (await VersionGuardadaAsync(repositorio, versionId, centroId, logger, ex.GetType().Name) is false)
                await BorrarSinPropagarAsync(almacen, archivo, logger, ex.GetType().Name);
            throw;
        }
    }

    /// <summary>
    /// Borra el PDF recién guardado de una publicación que falló antes de llegar al alta: no hubo escritura en la base, así
    /// que no puede referenciarlo ninguna versión.
    /// </summary>
    public static Task BorrarSinAltaAsync(
        IFileStorageService almacen, VersionInformacionCentro.ArchivoPublicado archivo, ILogger logger, string motivo) =>
        BorrarSinPropagarAsync(almacen, archivo, logger, motivo);

    /// <summary>true o false según la base; null si no se pudo comprobar (entonces el PDF se conserva).</summary>
    private static async Task<bool?> VersionGuardadaAsync(
        IDocumentoInformacionCentroRepository repositorio, Guid versionId, Guid centroId, ILogger logger, string motivo)
    {
        try
        {
            var guardada = await repositorio.VersionGuardadaAsync(versionId, centroId, CancellationToken.None);
            // Sin la clave ni datos personales: el identificador de la versión basta para revisarla.
            if (guardada is null)
                logger.LogWarning(
                    "No se pudo comprobar si la versión {VersionId} de la Información del Centro quedó guardada ({Motivo}): la conexión no ve el Centro; el PDF se conserva.",
                    versionId, motivo);
            else if (guardada.Value)
                logger.LogWarning(
                    "El alta de la versión {VersionId} de la Información del Centro falló ({Motivo}) pero la versión está guardada: un COMMIT confirmado y reintentado; el PDF se conserva.",
                    versionId, motivo);
            return guardada;
        }
        catch (Exception comprobacion)
        {
            logger.LogWarning(
                "No se pudo comprobar si la versión {VersionId} de la Información del Centro quedó guardada ({Motivo}, {TipoComprobacion}); el PDF se conserva.",
                versionId, motivo, comprobacion.GetType().Name);
            return null;
        }
    }

    private static async Task BorrarSinPropagarAsync(
        IFileStorageService almacen, VersionInformacionCentro.ArchivoPublicado archivo, ILogger logger, string motivo)
    {
        // Limpieza de mejor esfuerzo: un fallo al borrar no oculta el del alta, que es el que se relanza.
        try
        {
            await almacen.EliminarAsync(archivo.ArchivoUrl, CancellationToken.None);
        }
        catch (Exception borrado)
        {
            // Sin la clave ni datos personales: el motivo y el tipo del fallo bastan para buscar el huérfano.
            logger.LogWarning(
                "No se pudo borrar el PDF huérfano de una publicación de Información del Centro que no se confirmó ({Motivo}, {TipoBorrado}).",
                motivo, borrado.GetType().Name);
        }
    }
}
