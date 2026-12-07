using CaeManager.Domain.Auditoria;

namespace CaeManager.Application.Auditoria;

public interface IAuditoriaQueryContext
{
    IQueryable<RegistroAuditoria> RegistrosAuditoria { get; }

    /// <summary>
    /// Rastro de acceso a documentos sensibles (DEC-36, REC-099). Vive aquí y
    /// no en un contexto propio porque la consulta que lo sirve
    /// (<c>ObtenerAccesosDocumentosSensiblesQuery</c>) comparte el carácter
    /// administrativo del listado general del Tenant propietario
    /// (<c>ObtenerAuditoriaQuery</c> sin Id de ficha).
    /// </summary>
    IQueryable<RegistroAccesoDocumentoSensible> RegistrosAccesoDocumentoSensible { get; }
}
