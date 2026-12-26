using CaeManager.Application.Common;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Domain.Blindaje42;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Blindaje42.Queries.ObtenerJustificanteCertificacionTgssParaDescarga;

/// <summary>
/// Resuelve el justificante de una solicitud de certificación de la TGSS para el endpoint de descarga. Lo obtiene quien
/// ya ve esa solicitud en el historial (<c>ObtenerHistorialCertificacionesTgssQuery</c>), incluido el Usuario de Cliente
/// para sus propias contratistas (Chris, 2026-12-25): las mismas dos comprobaciones, el Cliente empresarial Y la Empresa.
///
/// <para>
/// Cada entrega queda en la auditoría antes de devolver la referencia, y si no se puede registrar no se entrega. Va por
/// <see cref="IRegistroAccesoDatoSensibleService"/> y no por el registro de Documentos sensibles porque la solicitud no
/// tiene <c>TipoDocumentoId</c> del que sacar una categoría: mismo criterio que <c>ObtenerAdjuntoParaDescargaQuery</c>.
/// Por lo mismo, sin rol efectivo (Soporte TALVEG en una Sesión Privilegiada, que no puede escribir en
/// <c>RegistrosAuditoria</c>) no se entrega.
/// </para>
/// </summary>
[AreaDelEncargo("Blindaje42")]
public record ObtenerJustificanteCertificacionTgssParaDescargaQuery(Guid SolicitudId) : IRequest<JustificanteParaDescargaDto?>;

public record JustificanteParaDescargaDto(string NombreArchivo, string ArchivoRuta);

public class ObtenerJustificanteCertificacionTgssParaDescargaQueryHandler(
    IBlindaje42QueryContext blindajeContext,
    IAlcanceDatosService alcanceDatos,
    ICurrentUserService currentUserService,
    IRegistroAccesoDatoSensibleService registroAcceso)
    : IRequestHandler<ObtenerJustificanteCertificacionTgssParaDescargaQuery, JustificanteParaDescargaDto?>
{
    public async Task<JustificanteParaDescargaDto?> Handle(
        ObtenerJustificanteCertificacionTgssParaDescargaQuery request, CancellationToken cancellationToken)
    {
        var fila = await blindajeContext.SolicitudesCertificacionTgss
            .Where(s => s.Id == request.SolicitudId && s.EvidenciaArchivoRuta != null)
            .Select(s => new { s.Id, s.ClienteId, s.EmpresaId, s.EvidenciaArchivoRuta, s.EvidenciaNombreArchivo })
            .FirstOrDefaultAsync(cancellationToken);

        if (fila is null) return null;
        if (await currentUserService.ObtenerRolEfectivoAsync() is null) return null;
        if (!await alcanceDatos.ClienteVisibleAsync(fila.ClienteId, cancellationToken) ||
            !await alcanceDatos.EmpresaVisibleAsync(fila.EmpresaId, cancellationToken))
            return null;

        await registroAcceso.RegistrarAsync(nameof(SolicitudCertificacionTgss), fila.Id, cancellationToken);

        return new JustificanteParaDescargaDto(fila.EvidenciaNombreArchivo ?? "evidencia", fila.EvidenciaArchivoRuta!);
    }
}
