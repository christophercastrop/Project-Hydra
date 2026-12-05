using CaeManager.Application.Documentos;
using CaeManager.Domain.Documentos;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Inbound.ContratosAcceso;

/// <summary>
/// El documento de respaldo de un «No aplica» (D-23), el mismo criterio al marcarlo y al cambiarlo al editar: un Documento
/// operativo del Tenant actual (una versión sustituida no respalda una autorización nueva). Lo que no lo cumple responde lo
/// mismo que lo que no existe.
/// </summary>
// shortcut: no aplica la cartera del Documento (DocumentoAlcanceExtensions.DocumentoLegibleAsync) porque necesita
// IProyectosQueryContext, una arista Inbound→Outbound congelada; un Gestor CAE con cartera acotada puede apuntar un Documento
// del Tenant que no ve. Se cierra cuando se decida de qué Documentos puede salir un respaldo o se abra esa arista.
public static class RespaldoNoAplica
{
    public static Task<bool> ValidoAsync(Guid documentoId, IDocumentosQueryContext documentosContext, CancellationToken cancellationToken) =>
        documentosContext.Documentos.Where(DocumentoOperativo.Expresion).AsNoTracking().AnyAsync(d => d.Id == documentoId, cancellationToken);
}
