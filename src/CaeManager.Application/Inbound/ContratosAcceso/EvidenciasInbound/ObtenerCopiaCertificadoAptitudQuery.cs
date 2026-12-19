using CaeManager.Application.Common;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.ContratosAcceso.LecturaInbound;
using CaeManager.Application.Inbound.ContratosAcceso.Queries.ObtenerLecturaInbound;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Domain.Auditoria;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace CaeManager.Application.Inbound.ContratosAcceso.EvidenciasInbound;

/// <summary>
/// La copia del certificado de aptitud que el Tenant TCE guardó al validar (Chris, 2026-12-19: hay que poder acreditar la
/// aptitud después de un accidente). La abre quien puede leer la evidencia, con la misma autoridad que
/// <see cref="ObtenerEvidenciaInboundPorIdQuery"/>. Es una copia propia: no pasa por la lectura entre Tenants, así que sigue
/// abriéndose tras una revocación del Tenant TEC, una sustitución del original o el fin del contrato.
/// <para>
/// Null = no encontrada, sin distinguir evidencia inexistente o de otro Tenant, fuera de la Asignación de Cartera, rol que no
/// valida, evidencia de otro tipo, evidencia anterior sin copia o archivo ausente. La referencia del archivo no sale.
/// </para>
/// </summary>
[AreaDelEncargo("ContratosAcceso")]
public record ObtenerCopiaCertificadoAptitudQuery(Guid EvidenciaId) : IRequest<ContenidoArchivoInboundDto?>;

public class ObtenerCopiaCertificadoAptitudQueryHandler(
    IEvidenciasInboundQueryContext evidenciasContext, IContratosAccesoQueryContext contratosContext,
    IAlcanceDatosService alcanceDatos, ICurrentUserService currentUser, IAutorizacionInbound autorizacionInbound,
    IFileStorageService almacen, IRegistroAccesoDocumentoSensibleService registroAcceso,
    ILogger<ObtenerCopiaCertificadoAptitudQueryHandler> registro)
    : IRequestHandler<ObtenerCopiaCertificadoAptitudQuery, ContenidoArchivoInboundDto?>
{
    public async Task<ContenidoArchivoInboundDto?> Handle(ObtenerCopiaCertificadoAptitudQuery request, CancellationToken cancellationToken)
    {
        if (!await autorizacionInbound.TieneAsync(CapacidadInbound.LeerInbound, cancellationToken))
            return null;

        var evidencia = await evidenciasContext.EvidenciasInbound.AsNoTracking()
            .FirstOrDefaultAsync(e => e.Id == request.EvidenciaId && e.SoloConclusionAptitud, cancellationToken);
        if (evidencia?.ArchivoUrl is not { } referencia
            || !await LecturaInboundAutoridad.PuedeLeerAsync(evidencia.ContratoAccesoId, contratosContext, alcanceDatos, currentUser, cancellationToken))
            return null;

        byte[] contenido;
        try
        {
            await using var flujo = await almacen.AbrirAsync(referencia, cancellationToken);
            using var memoria = new MemoryStream();
            await flujo.CopyToAsync(memoria, cancellationToken);
            contenido = memoria.ToArray();
        }
        catch (FileNotFoundException)
        {
            registro.LogWarning("La evidencia Inbound {EvidenciaId} tiene copia registrada pero su archivo no está en el almacén.", evidencia.Id);
            return null;
        }

        // Falla en cerrado: si la apertura no queda registrada, la excepción impide entregar el contenido.
        await registroAcceso.RegistrarSiSensibleAsync(evidencia.Id, evidencia.TipoDocumentoId, TipoAccesoDocumentoSensible.Apertura, cancellationToken);
        return new ContenidoArchivoInboundDto(contenido, OriginalesInbound.TipoMime(referencia));
    }
}
