using System.Resources;
using CaeManager.Application.Common;
using CaeManager.Domain.Common;
using CaeManager.Domain.Documentos;

namespace CaeManager.Application.Documentos;

internal static class EdicionDocumento
{
    private static readonly ResourceManager Textos = new(
        "CaeManager.Application.Documentos.Recursos.ErroresDocumento", typeof(EdicionDocumento).Assembly);

    // La aceptación puede confirmarse mientras la edición espera el bloqueo del original.
    public static async Task<Error?> GuardarAsync(IUnitOfWork unidad, CancellationToken ct)
    {
        try
        {
            await unidad.SaveChangesAsync(ct);
            return null;
        }
        catch (DocumentoValidadoException)
        {
            return Error.Crear("Documento.YaValidado", Textos.GetString("YaValidado")!);
        }
    }
}
