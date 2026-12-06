using CaeManager.Application.Common;
using CaeManager.Application.Common.Archivos;
using CaeManager.Application.Tenants.Encargo;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Documentos.Queries.ObtenerRevisionesIaPendientes;

/// <summary>
/// ¿Se puede abrir el archivo del Documento de esta revisión pendiente? La pantalla Revisión IA lo pregunta al seleccionar
/// una revisión para enseñar «Aceptar» solo si el visor puede enseñar el documento (decisión de Chris, 2026-12-06: sin
/// archivo visible no hay «Aceptar»). Responde con la misma comprobación que el visor (<see cref="ArchivoEnAlmacen"/>) y
/// con el mismo alcance (<see cref="ObtenerRevisionIaParaVisorQuery"/>): una revisión que quien pide no alcanza en la cola
/// es «no», igual que un archivo ausente. Solo orienta a la interfaz: quien decide es
/// <c>AplicarDeteccionIaDocumentoCommand</c>, que vuelve a comprobarlo.
/// </summary>
[AreaDelEncargo("Documentos")]
public record ComprobarArchivoRevisionIaQuery(Guid RevisionId) : IRequest<bool>;

public class ComprobarArchivoRevisionIaQueryHandler(
    IDocumentosQueryContext documentosContext,
    IAlcanceDatosService alcanceDatos,
    ICurrentUserService currentUserService,
    IFileStorageService almacenamiento)
    : IRequestHandler<ComprobarArchivoRevisionIaQuery, bool>
{
    public async Task<bool> Handle(ComprobarArchivoRevisionIaQuery request, CancellationToken cancellationToken)
    {
        if (!ColaRevisionIa.AccedeElRol(await currentUserService.ObtenerRolEfectivoAsync()))
            return false;

        var trabajadorIdsVisibles = await alcanceDatos.ObtenerTrabajadorIdsVisiblesAsync(cancellationToken);

        var pendiente = await ColaRevisionIa.Pendientes(documentosContext, trabajadorIdsVisibles)
            .Where(p => p.Revision.Id == request.RevisionId)
            .Select(p => new { p.Documento.ArchivoUrl })
            .FirstOrDefaultAsync(cancellationToken);

        return pendiente is not null
            && await ArchivoEnAlmacen.SePuedeAbrirAsync(almacenamiento, pendiente.ArchivoUrl, cancellationToken);
    }
}
