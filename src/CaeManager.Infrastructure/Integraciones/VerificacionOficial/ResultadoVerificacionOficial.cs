namespace CaeManager.Infrastructure.Integraciones.VerificacionOficial;

/// <summary>
/// Lo que un organismo contesta sobre un documento identificado por su código. El valor por defecto es el que no afirma
/// nada: un resultado sin rellenar nunca se lee como una verificación.
/// </summary>
internal enum DesenlaceVerificacionOficial
{
    /// <summary>El organismo contestó algo que su guía no describe, o que no cuadra consigo mismo. No dice nada del documento.</summary>
    RespuestaNoInterpretable = 0,

    /// <summary>No hubo contestación útil: red, tiempo agotado, acceso denegado o error declarado por el propio organismo.</summary>
    ServicioNoDisponible,

    /// <summary>La petición no llegó a consultarse: formato no válido, detectado aquí o por el organismo.</summary>
    PeticionInvalida,

    /// <summary>TGSS: el fichero enviado es idéntico al original que guarda el organismo.</summary>
    Coincide,

    /// <summary>AEAT: el código existe y el organismo devolvió el original. No compara nada con el fichero que se tenga.</summary>
    Encontrado,

    /// <summary>
    /// TGSS (<c>KO</c>): el fichero no es idéntico al original. Compara huellas de fichero, así que una reimpresión, un
    /// escaneo o un PDF vuelto a guardar dan lo mismo aunque su contenido sea auténtico: no significa falsificación.
    /// </summary>
    NoCoincide,

    /// <summary>El organismo no tiene ningún documento con ese código.</summary>
    CodigoInexistente,

    /// <summary>El documento existió y ya no vale: caducado (TGSS) o anulado (AEAT, que puede dar el CSV que lo sustituye).</summary>
    CaducadoOAnulado,

    /// <summary>AEAT: el documento existe y el organismo no permite cotejarlo por esta vía.</summary>
    NoCotejable,
}

/// <param name="Desenlace">Qué contestó el organismo.</param>
/// <param name="CodigoOrganismo">Código numérico de error o de resultado del organismo, si lo dio. No es el CEA ni el CSV.</param>
/// <param name="CsvSustituto">AEAT: CSV del documento que sustituye a uno anulado.</param>
/// <param name="DocumentoOriginal">AEAT: binario devuelto, ya comprobado contra la huella que lo acompaña.</param>
internal sealed record ResultadoVerificacionOficial(
    DesenlaceVerificacionOficial Desenlace,
    string? CodigoOrganismo = null,
    string? CsvSustituto = null,
    byte[]? DocumentoOriginal = null)
{
    /// <summary>Sin el CSV ni el contenido: el texto que genera un record acabaría en un log con los dos.</summary>
    public override string ToString() => $"{Desenlace} ({CodigoOrganismo ?? "sin código"})";
}