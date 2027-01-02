namespace CaeManager.Web.Features.AuditoriaIa.Pages;

/// <summary>
/// Distingue, en la columna «Tipo esperado» de Auditoría IA, el nombre de un tipo de documento (lo que la persona
/// reconoce) de la instrucción interna que el sistema manda al proveedor de IA cuando todavía no hay tipo
/// («documento CAE (tipo todavía no seleccionado…, infiérelo libremente del contenido)»). Esa instrucción se
/// guarda tal cual en <c>AuditoriaExtraccionIa.TipoEsperado</c> y no es un texto para la pantalla.
/// </summary>
internal static class TipoEsperadoAuditoriaIa
{
    // shortcut: las constantes viven en Application y son privadas, así que aquí se reconocen por un marcador de su
    // texto en vez de por un centinela compartido; mejorar cuando Application exponga un valor o una lista de
    // instrucciones internas (hoy solo lo fija el test por reflexión de AuditoriaIaPantallaTests).
    /// <summary>
    /// Las cuatro instrucciones internas vigentes: tres piden al proveedor que infiera el tipo «libremente»
    /// (<c>DetectarCamposDocumentoCommandHandler</c>, <c>DetectarActualizacionDocumentoDesdeAdjuntoCommandHandler</c> y
    /// <c>LecturaVegaAdjuntosEntrantesService</c>) y la cuarta describe un formulario en blanco
    /// (<c>DetectarCamposPlantillaCommandHandler</c>). Un nombre del catálogo de tipos de documento no lleva esas
    /// expresiones. El test lee las cuatro constantes por reflexión y falla si una cambia y deja de reconocerse.
    /// </summary>
    private static readonly string[] Marcadores = ["libremente", "formulario/plantilla"];

    public static bool EsInstruccionInterna(string tipoEsperado) =>
        Marcadores.Any(m => tipoEsperado.Contains(m, StringComparison.OrdinalIgnoreCase));
}