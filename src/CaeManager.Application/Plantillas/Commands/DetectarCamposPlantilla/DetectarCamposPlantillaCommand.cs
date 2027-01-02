using CaeManager.Application.Common;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Domain.Plantillas;

namespace CaeManager.Application.Plantillas.Commands.DetectarCamposPlantilla;

/// <summary>
/// Propone campos al abrir un borrador sin elementos. Requiere autorización de escritura
/// porque el router documental guarda la auditoría de IA y puede guardar la extracción en caché.
/// El editor guarda los candidatos en el borrador mediante otro comando. La confirmación
/// corresponde al Gestor CAE (ADR-010 § 2.4).
///
/// La rama <see cref="FormatoOrigenPlantilla.PdfVisual"/> es consumidora de IA y lleva
/// gate de Nivel 0 (DEC-33, REC-035): sin instrucción de tratamiento vigente del Tenant
/// propietario devuelve la lista vacía sin enviar el PDF a ningún proveedor. La rama
/// <see cref="FormatoOrigenPlantilla.PdfConCampos"/> no lo lleva porque no usa IA.
/// </summary>
[AreaDelEncargo("Plantillas")]
public record DetectarCamposPlantillaCommand(Guid PlantillaDocumentoVersionId, byte[] Contenido, FormatoOrigenPlantilla Formato)
    : ICommand<IReadOnlyList<PlantillaElementoCandidatoDto>>
{
    /// <summary>La devuelve el editor salvo si se transfiere al proceso de detección pendiente.</summary>
    public ReservaMemoriaDocumentos? ReservaEntrada { get; init; }
}

/// <summary>
/// Candidato transitorio — misma forma que el constructor de
/// <see cref="PlantillaElemento"/> menos <c>PlantillaDocumentoVersionId</c>.
/// </summary>
public record PlantillaElementoCandidatoDto(
    TipoElementoPlantilla Tipo,
    int Pagina,
    double X,
    double Y,
    double Ancho,
    double Alto,
    string EtiquetaVisible,
    string? NombreCampoAcroForm,
    FuenteDatoPlantilla? FuenteDatoSugerida,
    int Confianza);
