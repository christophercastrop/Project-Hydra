using CaeManager.Application.Documentos.Commands.ApuntarArchivoSubido;
using MediatR;

namespace CaeManager.Application.Common.Archivos;

/// <summary>
/// La forma de guardar un archivo desde una pantalla, cuando el comando que lo usará llega después o no llega nunca: su
/// clave queda apuntada antes de que el archivo exista. Si no se puede apuntar, no se escribe.
/// </summary>
public static class SubidaApuntada
{
    public static Task<string> GuardarSubidaAsync(
        this IFileStorageService almacen, ISender mediador, Stream contenido, string nombreArchivoOriginal,
        CancellationToken cancellationToken = default) =>
        almacen.GuardarApuntandoAsync(contenido, nombreArchivoOriginal, async (clave, ct) =>
        {
            var resultado = await mediador.Send(new ApuntarArchivoSubidoCommand(clave), ct);
            if (resultado.EsFallido)
                throw new InvalidOperationException($"No se apuntó el archivo que se iba a guardar ({resultado.Error.Codigo}).");
        }, cancellationToken);
}
