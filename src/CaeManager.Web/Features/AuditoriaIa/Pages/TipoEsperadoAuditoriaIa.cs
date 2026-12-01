namespace CaeManager.Web.Features.AuditoriaIa.Pages;

/// <summary>
/// Distingue, en la columna «Tipo esperado» de Auditoría IA, el nombre de un tipo de documento (lo que la persona
/// reconoce) de la instrucción interna que el sistema manda al proveedor de IA cuando todavía no hay tipo
/// («documento CAE (tipo todavía no seleccionado…, infiérelo libremente del contenido)»). Esa instrucción se
/// guarda tal cual en <c>AuditoriaExtraccionIa.TipoEsperado</c> y no es un texto para la pantalla.
/// </summary>
internal static class TipoEsperadoAuditoriaIa
{
    /// <summary>
    /// Las tres instrucciones internas vigentes (<c>DetectarCamposDocumentoQueryHandler</c>,
    /// <c>DetectarActualizacionDocumentoDesdeAdjuntoQueryHandler</c> y <c>LecturaVegaAdjuntosEntrantesService</c>) piden al
    /// proveedor que infiera el tipo «libremente». Un nombre del catálogo de tipos de documento no lleva esa
    /// expresión. <c>TipoEsperadoAuditoriaIaTests</c> lee las tres constantes por reflexión y falla si una cambia
    /// y deja de reconocerse.
    /// </summary>
    private const string Marcador = "libremente";

    public static bool EsInstruccionInterna(string tipoEsperado) =>
        tipoEsperado.Contains(Marcador, StringComparison.OrdinalIgnoreCase);
}
