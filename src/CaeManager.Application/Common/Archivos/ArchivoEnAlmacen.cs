namespace CaeManager.Application.Common.Archivos;

/// <summary>
/// ¿Se puede abrir el archivo de un Documento? Es la condición con la que el visor responde 404
/// (<c>DocumentosEndpoints.AbrirConRegistroAsync</c>): sin clave de archivo, o con una clave que el almacén del Tenant
/// activo no tiene, «no». Se pregunta con <see cref="IFileStorageService.ExisteAsync"/>: no lee ni descifra el archivo y no
/// entrega contenido, así que no deja registro de acceso. Un archivo presente pero dañado sí se considera abrible aquí (el
/// visor fallaría con 500, no con 404): la regla es sobre el archivo ausente.
///
/// <para>
/// La usa la Revisión IA para no dejar aceptar una lectura de un documento que nadie puede ver (decisión de Chris,
/// 2026-12-06: sin archivo visible no hay «Aceptar»): el servidor la impone en <c>AplicarDeteccionIaDocumentoCommand</c>
/// y la interfaz la pregunta con <c>ComprobarArchivoRevisionIaQuery</c>.
/// </para>
/// </summary>
public static class ArchivoEnAlmacen
{
    public static async Task<bool> SePuedeAbrirAsync(
        IFileStorageService almacenamiento, string? archivoUrl, CancellationToken cancellationToken) =>
        archivoUrl is not null && await almacenamiento.ExisteAsync(archivoUrl, cancellationToken);
}
