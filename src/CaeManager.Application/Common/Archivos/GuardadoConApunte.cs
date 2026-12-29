namespace CaeManager.Application.Common.Archivos;

/// <summary>
/// La forma de guardar un archivo desde un comando que después guarda la fila que lo nombra: su clave queda apuntada, y
/// confirmada, antes de que el archivo exista (<see cref="Domain.Archivos.ArchivoPendienteDeReferencia"/>). Si no se puede
/// apuntar, no se escribe. Desde una pantalla, <see cref="SubidaApuntada"/>. No sirve dentro de una transacción abierta: el
/// apunte se desharía con ella y el archivo no.
/// </summary>
public sealed class GuardadoConApunte(
    IFileStorageService almacen, ITenantActual tenantActual, IRegistroArchivosPendientes registro)
{
    internal Task EliminarSinReferenciaAsync(string clave, CancellationToken cancellationToken) =>
        almacen.EliminarAsync(clave, cancellationToken);

    public Task<string> GuardarAsync(Stream contenido, string nombreArchivoOriginal, CancellationToken cancellationToken) =>
        almacen.GuardarApuntandoAsync(contenido, nombreArchivoOriginal, (clave, ct) =>
            tenantActual.TenantId is { } tenantId && ClavesDeAlmacen.EsDeLaCarpetaDelTenant(clave, tenantId)
                ? registro.ApuntarAsync(tenantId, clave, ct)
                : throw new InvalidOperationException("La clave del archivo no es del Tenant activo."),
            cancellationToken);
}
