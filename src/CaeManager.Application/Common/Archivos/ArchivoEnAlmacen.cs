namespace CaeManager.Application.Common.Archivos;

/// <summary>
/// ¿Se puede abrir el archivo de un Documento? Es la misma comprobación con la que el visor decide si lo sirve
/// (<c>DocumentosEndpoints.AbrirConRegistroAsync</c>): sin clave de archivo, o con una clave que el almacén del Tenant
/// activo no encuentra (<see cref="FileNotFoundException"/>), el visor responde 404 y aquí la respuesta es «no». Abre y
/// cierra el flujo sin entregar contenido, así que no deja registro de acceso: no es una apertura para nadie.
///
/// <para>
/// La usa la Revisión IA para no dejar aceptar una lectura de un documento que nadie puede ver (decisión de Chris,
/// 2026-12-06: sin archivo visible no hay «Aceptar»): el servidor la impone en <c>AplicarDeteccionIaDocumentoCommand</c>
/// y la interfaz la pregunta con <c>ComprobarArchivoRevisionIaQuery</c>. Cualquier otro fallo del almacén (presupuesto
/// de memoria agotado, que es transitorio) se propaga: no es un archivo ausente.
/// </para>
/// </summary>
public static class ArchivoEnAlmacen
{
    public static async Task<bool> SePuedeAbrirAsync(
        IFileStorageService almacenamiento, string? archivoUrl, CancellationToken cancellationToken)
    {
        if (archivoUrl is null)
            return false;

        try
        {
            await using var flujo = await almacenamiento.AbrirAsync(archivoUrl, cancellationToken);
            return true;
        }
        catch (FileNotFoundException)
        {
            return false;
        }
    }
}
