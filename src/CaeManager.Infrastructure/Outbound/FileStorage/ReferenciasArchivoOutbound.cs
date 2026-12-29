using CaeManager.Domain.Blindaje42;
using CaeManager.Domain.Comunicaciones;
using CaeManager.Domain.Subcontratas;
using CaeManager.Infrastructure.FileStorage;

namespace CaeManager.Infrastructure.Outbound.FileStorage;

/// <summary>
/// Los campos de Outbound que guardan una clave del almacenamiento de archivos, aportados a los barridos del Núcleo por su
/// puerto de contribución (ADR-013, mecanismo 10), igual que los de Inbound.
/// </summary>
public sealed class ReferenciasArchivoOutbound : IContribucionReferenciasArchivo
{
    public const string NombreDelModulo = "Outbound";

    public string Modulo => NombreDelModulo;

    public IReadOnlyList<CampoReferenciaArchivo> Campos { get; } =
    [
        CampoReferenciaArchivo.De<AdjuntoMensaje>(nameof(AdjuntoMensaje.ArchivoUrl)),
        CampoReferenciaArchivo.De<SolicitudCertificacionTgss>(nameof(SolicitudCertificacionTgss.EvidenciaArchivoRuta)),
        CampoReferenciaArchivo.De<VerificacionExternaSubcontrata>(nameof(VerificacionExternaSubcontrata.EvidenciaArchivoRuta))
    ];
}
