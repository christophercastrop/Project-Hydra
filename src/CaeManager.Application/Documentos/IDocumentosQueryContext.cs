using CaeManager.Domain.Documentos;

namespace CaeManager.Application.Documentos;

public interface IDocumentosQueryContext
{
    IQueryable<Documento> Documentos { get; }
    /// <summary>Comprueba el Id reservado en el Tenant propietario, incluso en historial o con baja lógica, antes de compensar una subida.</summary>
    Task<bool> ExisteDocumentoReservadoAsync(Guid id, CancellationToken cancellationToken);
    IQueryable<RevisionIaDocumento> RevisionesIaDocumento { get; }
    IQueryable<AprobacionDocumento> AprobacionesDocumento { get; }
    IQueryable<VerificacionDocumentoOficial> VerificacionesDocumentoOficial { get; }
    IQueryable<FirmaDigitalDocumento> FirmasDigitalesDocumento { get; }
    IQueryable<FirmaEnCampoDocumento> FirmasEnCampoDocumento { get; }
    IQueryable<FirmaGuardadaUsuario> FirmasGuardadasUsuario { get; }
    IQueryable<SelloEmpresa> SellosEmpresa { get; }
    IQueryable<AcreditacionDocumentoPlataforma> AcreditacionesDocumentoPlataforma { get; }
    IQueryable<RechazoAcreditacionDocumentoPlataforma> RechazosAcreditacionDocumentoPlataforma { get; }
    IQueryable<CambioEstadoAcreditacionPlataforma> CambiosEstadoAcreditacionPlataforma { get; }
}
