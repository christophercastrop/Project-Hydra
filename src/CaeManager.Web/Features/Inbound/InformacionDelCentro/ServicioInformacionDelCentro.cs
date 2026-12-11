using CaeManager.Application.Common;

namespace CaeManager.Web.Features.Inbound.InformacionDelCentro;

/// <summary>Modalidad del acuse que pide un documento de Información del Centro: la Empresa contratista lo firma o acusa su lectura.</summary>
public enum ModalidadInformacion
{
    Firmado,
    Leido,
}

/// <summary>Tipo de un documento de Información del Centro, con la etiqueta de la maqueta (decisión de Chris del 2026-12-10).</summary>
public enum TipoInformacion
{
    InformacionRiesgos,
    MedidasEmergencia,
    OtraInstruccion,
}

/// <summary>El acuse de una Empresa contratista sobre la versión vigente de un documento.</summary>
public sealed record AcuseEmpresaContratista(string Empresa, bool AlDia, string Estado, string Quien);

/// <summary>Una versión publicada de un documento, con lo que cambió; <see cref="Id"/> es el que devuelve su publicación.</summary>
public sealed record VersionInformacion(string Version, DateOnly Fecha, string Cambio, Guid Id = default);

/// <summary>
/// Un documento de Información del Centro con su versión vigente y los acuses de las Empresas contratistas a las que se les
/// pide. <see cref="Token"/> es la versión del documento para la concurrencia optimista al publicar una versión nueva, y
/// <see cref="Numero"/> el número de la vigente.
/// </summary>
public sealed record DocumentoInformacionCentro(
    Guid Id, Guid CentroId, string Centro, string Nombre, string Tipo, ModalidadInformacion Modalidad,
    string Version, DateOnly Fecha, IReadOnlyList<AcuseEmpresaContratista> Empresas,
    IReadOnlyList<VersionInformacion> Versiones, Guid Token = default, int Numero = 1)
{
    public int EmpresasTotal => Empresas.Count;

    public int EmpresasAlDia => Empresas.Count(e => e.AlDia);

    /// <summary>Hay Empresas contratistas sin el acuse de la versión vigente.</summary>
    public bool Pendiente => EmpresasAlDia < EmpresasTotal;

    /// <summary>La etiqueta de la versión que se crearía al publicar una nueva.</summary>
    public string VersionNueva => $"v{Numero + 1}";
}

/// <summary>Un Centro en el que el usuario puede añadir un documento.</summary>
public sealed record CentroInformacion(Guid Id, string Nombre);

/// <summary>
/// Si el usuario puede publicar (la capacidad Gestionar del lado del Tenant TCE, que no tiene con papel Outbound ni con un rol
/// sin escritura) y, si puede, los Centros en los que el Command publicaría.
/// </summary>
public sealed record CentrosParaPublicar(bool PuedePublicar, IReadOnlyList<CentroInformacion> Centros)
{
    public static CentrosParaPublicar SinPublicacion { get; } = new(false, []);
}

/// <summary>
/// Un PDF elegido en el formulario, con su nombre y la reserva que lo cubre; al publicar, el handler hace crecer esa misma
/// reserva hasta cubrir el cifrado.
/// </summary>
public sealed record ArchivoInformacion(byte[] Contenido, string Nombre, ReservaMemoriaDocumentos ReservaGuardado);

/// <summary>El resultado de publicar: el error que enseñar, o null si se publicó; <see cref="Id"/> es lo que devolvió la publicación.</summary>
public sealed record ResultadoPublicacion(string? Error, Guid Id = default)
{
    public bool Exito => Error is null;

    public static ResultadoPublicacion Publicada(Guid id) => new(null, id);
}

/// <summary>
/// Puerto de «Información del Centro» (tarjeta 15 y pestaña de la 14): documentos por Centro con versión y acuse por Empresa
/// contratista, y la publicación del Tenant TCE (documento nuevo y versión nueva). Las lecturas devuelven null cuando no
/// están disponibles.
/// </summary>
public interface IInformacionDelCentro
{
    /// <param name="centroId">Solo los documentos de este Centro; null para los de todos los Centros.</param>
    Task<IReadOnlyList<DocumentoInformacionCentro>?> ListarAsync(Guid? centroId, CancellationToken cancellationToken = default);

    /// <summary>Si el usuario puede publicar y en qué Centros; null si no se pudo leer.</summary>
    Task<CentrosParaPublicar?> CentrosAsync(CancellationToken cancellationToken = default);

    /// <summary>Añade un documento y publica su v1.</summary>
    Task<ResultadoPublicacion> PublicarAsync(
        Guid centroId, string nombre, TipoInformacion tipo, ModalidadInformacion modalidad, ArchivoInformacion archivo,
        CancellationToken cancellationToken = default);

    /// <summary>Publica una versión nueva de un documento, con lo que cambia; <paramref name="token"/> es el que se vio.</summary>
    Task<ResultadoPublicacion> PublicarVersionAsync(
        Guid documentoId, Guid token, ArchivoInformacion archivo, string cambio, CancellationToken cancellationToken = default);
}
