namespace CaeManager.Infrastructure.Integraciones.VerificacionOficial;

/// <summary>
/// Los únicos destinos a los que estos clientes pueden llamar: los entornos de prueba que publican la TGSS y la AEAT, con
/// datos ficticios. Son constantes y no configuración a propósito: el uso real está bloqueado (D-N3, matizada por Chris el
/// 2026-12-12 a «solo pruebas») y habilitarlo debe exigir un cambio de código revisado, no una variable de entorno.
/// </summary>
internal static class EntornosPruebasOficiales
{
    public static readonly Uri Tgss = new("https://ws.seg-social.gob.es/AFHS_Dummy_Pro");

    public static readonly Uri AeatCertificadoPersonal = new("https://prewww1.aeat.es/wlpl/KATA-APLI/CotejoInternetV1SOAP");

    public static readonly Uri AeatCertificadoSello = new("https://prewww10.aeat.es/wlpl/KATA-APLI/CotejoInternetV1SOAP");
}