using CaeManager.Application.Common;

namespace CaeManager.Application.Tests.Common;

/// <summary>Fake en memoria — nunca toca disco ni red real (ver Project-Hydra-Negocio/tecnico/CODING_STANDARDS.md).</summary>
public class FileStorageServiceFalso : IFileStorageService
{
    private readonly Dictionary<string, byte[]> _archivos = [];
    private int _contador;

    public Guid? TenantId { get; set; }

    /// <summary>Cuántos archivos se guardaron — para probar que un fallo posterior no deja un blob huérfano.</summary>
    public int ArchivosGuardados => _archivos.Count;

    public Task<string> GuardarAsync(Stream contenido, string nombreArchivoOriginal, CancellationToken cancellationToken = default)
    {
        using var memoria = new MemoryStream();
        contenido.CopyTo(memoria);

        var prefijo = TenantId is { } tenantId ? $"{tenantId:N}/" : "";
        var identificador = $"{prefijo}falso-{++_contador}-{nombreArchivoOriginal}";
        _archivos[identificador] = memoria.ToArray();
        return Task.FromResult(identificador);
    }

    /// <summary>Si se informa, <see cref="AbrirAsync"/> la lanza: para probar un almacenamiento sin hueco en el presupuesto de memoria.</summary>
    public Exception? ExcepcionAlAbrir { get; set; }

    public Task<Stream> AbrirAsync(string identificador, CancellationToken cancellationToken = default)
    {
        if (ExcepcionAlAbrir is not null)
            throw ExcepcionAlAbrir;

        // Como el almacén real: una clave que no tiene es FileNotFoundException (IFileStorageService.AbrirAsync).
        return _archivos.TryGetValue(identificador, out var contenido)
            ? Task.FromResult<Stream>(new MemoryStream(contenido))
            : throw new FileNotFoundException("No encontramos el archivo solicitado.");
    }

    /// <summary>Si se informa, <see cref="EliminarAsync"/> la lanza sin borrar: para probar la limpieza best-effort que solo avisa.</summary>
    public Exception? ExcepcionAlEliminar { get; set; }

    public Task EliminarAsync(string identificador, CancellationToken cancellationToken = default)
    {
        if (ExcepcionAlEliminar is not null)
            throw ExcepcionAlEliminar;

        _archivos.Remove(identificador);
        return Task.CompletedTask;
    }
}
