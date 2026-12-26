using CaeManager.Application.Common;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Domain.Blindaje42;
using MediatR;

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
    ISolicitudCertificacionTgssRepository repositorio,
    IAlcanceDatosService alcanceDatos,
    ICurrentUserService currentUserService,
    IRegistroAccesoDatoSensibleService registroAcceso)
    : IRequestHandler<ObtenerJustificanteCertificacionTgssParaDescargaQuery, JustificanteParaDescargaDto?>
{
    public async Task<JustificanteParaDescargaDto?> Handle(
        ObtenerJustificanteCertificacionTgssParaDescargaQuery request, CancellationToken cancellationToken)
    {
        // Por el repositorio, como al registrar la respuesta: no devuelve la solicitud de una Empresa eliminada, que tampoco
        // sale en la lista desde la que se abre el historial.
        var solicitud = await repositorio.ObtenerPorIdAsync(request.SolicitudId, cancellationToken);
        if (solicitud?.EvidenciaArchivoRuta is not { } ruta) return null;
        if (await currentUserService.ObtenerRolEfectivoAsync() is null) return null;
        if (!await alcanceDatos.ClienteVisibleAsync(solicitud.ClienteId, cancellationToken) ||
            !await alcanceDatos.EmpresaVisibleAsync(solicitud.EmpresaId, cancellationToken))
            return null;

        await registroAcceso.RegistrarAsync(nameof(SolicitudCertificacionTgss), solicitud.Id, cancellationToken);

        return new JustificanteParaDescargaDto(solicitud.EvidenciaNombreArchivo ?? "evidencia", ruta);
    }
}
