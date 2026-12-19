using CaeManager.Application.Auditoria;
using CaeManager.Application.TiposDocumento;
using CaeManager.Domain.Documentos;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Inbound.ContratosAcceso.EvidenciasInbound;

/// <summary>
/// La copia del certificado de aptitud se registra con el Id de su evidencia: el nombre que ve el Administrador en la consulta
/// de accesos sale del tipo de esa evidencia, o del propio certificado aunque el Tenant renombrara después el tipo.
/// </summary>
public sealed class TitulosEvidenciasInbound(
    IEvidenciasInboundQueryContext evidenciasContext,
    ITiposDocumentoQueryContext tiposDocumentoContext) : IContribucionTitulosDocumentoSensible
{
    public async Task<IReadOnlyDictionary<Guid, string>> ObtenerTitulosAsync(
        IReadOnlyCollection<Guid> recursos, CancellationToken cancellationToken)
    {
        var ids = recursos.ToArray();
        return await (
                from evidencia in evidenciasContext.EvidenciasInbound
                join tipo in tiposDocumentoContext.TiposDocumento on evidencia.TipoDocumentoId equals tipo.Id
                where ids.Contains(evidencia.Id)
                select new { evidencia.Id, Nombre = evidencia.SoloConclusionAptitud ? TipoDocumento.NombreCertificadoAptitud : tipo.Nombre })
            .ToDictionaryAsync(e => e.Id, e => e.Nombre, cancellationToken);
    }
}
