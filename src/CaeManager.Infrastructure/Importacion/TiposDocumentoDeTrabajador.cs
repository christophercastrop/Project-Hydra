using CaeManager.Application.Importacion;
using CaeManager.Application.TiposDocumento;
using CaeManager.Domain.Documentos;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Infrastructure.Importacion;

internal sealed class TiposDocumentoDeTrabajador
{
    private readonly ILookup<string, (bool Archivado, AmbitoAplicacion Ambito)> _porNombre;

    private TiposDocumentoDeTrabajador(ILookup<string, (bool Archivado, AmbitoAplicacion Ambito)> porNombre) =>
        _porNombre = porNombre;

    public static async Task<TiposDocumentoDeTrabajador> CargarAsync(
        ITiposDocumentoQueryContext contexto, CancellationToken cancellationToken)
    {
        var tipos = await contexto.TiposDocumento
            .Select(t => new { t.Nombre, t.Archivado, t.AmbitoAplicacion })
            .ToListAsync(cancellationToken);
        return new(tipos.ToLookup(t => t.Nombre, t => (t.Archivado, t.AmbitoAplicacion), StringComparer.OrdinalIgnoreCase));
    }

    public string? MotivoDeOmision(string nombre)
    {
        if (!_porNombre.Contains(nombre)) return MotivosDeOmision.TipoDocumentoNoExiste;
        var tipos = _porNombre[nombre];
        if (tipos.All(t => t.Archivado)) return MotivosDeOmision.TipoDocumentoArchivado;
        return tipos.Any(t => !t.Archivado && t.Ambito == AmbitoAplicacion.Trabajador)
            ? null
            : MotivosDeOmision.TipoDocumentoDeOtroAmbito;
    }
}
