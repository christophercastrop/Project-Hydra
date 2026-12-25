namespace CaeManager.Application.Inbound.CredencialesAcceso;

/// <summary>
/// Cuánto sigue verificando una clave de firma de credenciales retirada por una rotación ordinaria (DECISION_LOG
/// 2026-11-25, «Llavero de claves de credencial»): hasta que caducan los carnés que firmó y 30 días más. Como un carné vale
/// hasta un año (DECISION_LOG 2026-12-24, punto 1), la clave retirada puede verificar algo más de un año. La última fecha
/// máxima es la mayor que firmó mientras fue la activa; una vez retirada ya no firma, así que su fin de verificación queda fijo.
///
/// <para>
/// Los 30 días son solo para verificar salidas: pasada su fecha máxima, un token ya no entra
/// (<see cref="CredencialVerificada.Admite"/> mira la fecha), pero la salida sobre una entrada abierta sigue verificando (DI-4 y
/// O0-3b, <see cref="CredencialVerificada.Cubre"/>: con el token caducado, de una serie antigua o con la credencial revocada o en
/// estado Caducada). Una clave retirada que nunca firmó no verifica nada y se descarta.
/// </para>
///
/// <para>
/// La rotación ordinaria, por tanto, no corta ningún carné. Para cortar al momento está la de emergencia, que no aplica este
/// plazo: retira todas las claves (plan AF-03, § 4: «una rotación de emergencia obliga a descargar de nuevo todos los carnés»).
/// </para>
/// </summary>
public static class ConservacionClaveFirmaCredencial
{
    /// <summary>Días de más, tras caducar el último carné firmado con la clave, para registrar salidas.</summary>
    public const int DiasTrasUltimaFechaMaxima = 30;

    /// <summary>Último día (de negocio, Europe/Madrid) en que verifica una clave retirada; <c>null</c> si nunca firmó.</summary>
    public static DateOnly? VerificaHasta(DateOnly? ultimaFechaMaxima) =>
        ultimaFechaMaxima?.AddDays(DiasTrasUltimaFechaMaxima);

    /// <summary><c>true</c> mientras <paramref name="hoy"/> no pase de <see cref="VerificaHasta"/>, ese día incluido.</summary>
    public static bool SigueVerificando(DateOnly? ultimaFechaMaxima, DateOnly hoy) =>
        VerificaHasta(ultimaFechaMaxima) is { } fin && hoy <= fin;
}
