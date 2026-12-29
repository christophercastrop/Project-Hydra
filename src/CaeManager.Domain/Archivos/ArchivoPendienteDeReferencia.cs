using CaeManager.Domain.Common;

namespace CaeManager.Domain.Archivos;

/// <summary>
/// Un archivo que se va a escribir, o ya está escrito, en el almacenamiento del Tenant propietario y que todavía puede no
/// tener ningún Documento ni versión de plantilla que lo referencie (issue #2123, decisión de 2026-11-16: opción A). Se
/// apunta justo antes de escribir el archivo, en su propia transacción, para que ninguna caída posterior (al escribir, en
/// el alta, una cancelación o un commit ambiguo) lo deje huérfano sin rastro. Por eso puede haber una fila sin archivo.
///
/// <para>
/// La fila es del Tenant propietario de los datos (<see cref="EntidadConTenant.TenantId"/>, con su RLS), no de la
/// plataforma: el archivo vive en la carpeta de ese Tenant y su borrado lo decide lo que ese Tenant referencia. La
/// quita, en su misma transacción, el guardado que estrena la clave en cualquier columna de archivo
/// (<c>TomaDeArchivoApuntadoInterceptor</c>), y el recuento de Infrastructure, apagado de serie, dice cuántas pasan de 24 h
/// desde <see cref="GuardadoEnUtc"/> sin que nadie referencie su archivo. El recuento solo lee.
/// </para>
/// </summary>
public class ArchivoPendienteDeReferencia : EntidadConTenant
{
    /// <summary>El almacén abre la carpeta del Tenant propietario y el último tramo de la clave.</summary>
    public static string FormaDelApunte(string clave)
    {
        var (primera, ultima) = (clave.IndexOf('/'), clave.LastIndexOf('/'));
        return primera == ultima ? clave : clave[..primera] + clave[ultima..];
    }

    /// <summary>
    /// La mayor de las columnas que referenciarán la clave (<c>Documento.ArchivoUrl</c> y
    /// <c>PlantillaDocumentoVersion.ArchivoOriginalUrl</c>): una clave válida para cualquiera de las dos cabe aquí.
    /// </summary>
    public const int LongitudMaximaClave =
        Documentos.Documento.LongitudMaximaArchivoUrl > Plantillas.PlantillaDocumentoVersion.LongitudMaximaArchivoOriginalUrl
            ? Documentos.Documento.LongitudMaximaArchivoUrl
            : Plantillas.PlantillaDocumentoVersion.LongitudMaximaArchivoOriginalUrl;

    /// <summary>La clave opaca que el almacenamiento generó para el archivo.</summary>
    public string Clave { get; private set; } = string.Empty;

    /// <summary>Cuándo se apuntó, en la hora de la base: desde aquí cuentan las 24 h del recuento.</summary>
    public DateTime GuardadoEnUtc { get; private set; }

    private ArchivoPendienteDeReferencia() { }

    public ArchivoPendienteDeReferencia(string clave, DateTime guardadoEnUtc)
    {
        if (string.IsNullOrWhiteSpace(clave))
            throw new ArgumentException("Un archivo pendiente de referencia tiene clave.", nameof(clave));
        if (clave.Length > LongitudMaximaClave)
            throw new ArgumentException("La clave del archivo pasa de la longitud admitida.", nameof(clave));

        // Una hora local o sin zona reetiquetada como UTC desplazaría las 24 h del recuento: solo se admite UTC.
        if (guardadoEnUtc.Kind != DateTimeKind.Utc)
            throw new ArgumentException("La hora de guardado de un archivo pendiente de referencia va en UTC.", nameof(guardadoEnUtc));

        Clave = clave;
        GuardadoEnUtc = guardadoEnUtc;
    }
}
