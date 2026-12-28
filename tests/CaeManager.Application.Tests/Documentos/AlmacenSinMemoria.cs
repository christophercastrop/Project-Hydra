using CaeManager.Application.Common;

namespace CaeManager.Application.Tests.Documentos;

/// <summary>Un almacén que no encuentra memoria libre para abrir ningún archivo.</summary>
public sealed class AlmacenSinMemoria : IFileStorageService
{
    public Task<string> GuardarAsync(Stream contenido, string nombreArchivoOriginal, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();

    public Task<Stream> AbrirAsync(string identificador, CancellationToken cancellationToken = default) =>
        throw new PresupuestoMemoriaAgotadoException();

    public Task EliminarAsync(string identificador, CancellationToken cancellationToken = default) => throw new NotSupportedException();
}
