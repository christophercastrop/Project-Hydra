namespace CaeManager.Application.Inbound.CredencialesAcceso;

/// <summary>
/// Cuánto sigue verificando una clave de firma de credenciales retirada por una rotación ordinaria (DECISION_LOG
/// 2026-11-25, «Llavero de claves de credencial»: la clave pública se conserva 30 días después de su última fecha máxima,
/// solo para verificar salidas). La última fecha máxima es la mayor que firmó mientras fue la activa; una vez retirada ya
/// no firma, así que su fin de verificación queda fijo.
///
/// <para>
/// «Solo para verificar salidas»: pasada su fecha máxima, un token ya no entra (<see cref="CredencialVerificada.Admite"/>
/// mira la fecha); los 30 días solo sirven para que la salida sobre una entrada abierta (DI-4 y O0-3b: con el token caducado,
/// de una serie antigua o con la credencial revocada o en estado Caducada, <see cref="CredencialVerificada.Cubre"/>) siga
/// verificando. Una clave retirada que nunca firmó no verifica
/// nada y se descarta. La rotación de emergencia no aplica este plazo: retira todas las claves al momento (plan AF-03,
/// § 4: «una rotación de emergencia obliga a descargar de nuevo todos los carnés»).
/// </para>
/// </summary>
public static class ConservacionClaveFirmaCredencial
{
    public const int DiasTrasUltimaFechaMaxima = 30;

    /// <summary>Último día (de negocio, Europe/Madrid) en que verifica una clave retirada; <c>null</c> si nunca firmó.</summary>
    public static DateOnly? VerificaHasta(DateOnly? ultimaFechaMaxima) =>
        ultimaFechaMaxima?.AddDays(DiasTrasUltimaFechaMaxima);

    /// <summary><c>true</c> mientras <paramref name="hoy"/> no pase de <see cref="VerificaHasta"/>, ese día incluido.</summary>
    public static bool SigueVerificando(DateOnly? ultimaFechaMaxima, DateOnly hoy) =>
        VerificaHasta(ultimaFechaMaxima) is { } fin && hoy <= fin;
}
