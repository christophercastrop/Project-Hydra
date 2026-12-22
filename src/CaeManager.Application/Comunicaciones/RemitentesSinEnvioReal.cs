namespace CaeManager.Application.Comunicaciones;

/// <summary>
/// Remitentes de los mensajes salientes que se guardan en un hilo pero no salen de TALVEG. Los escriben quienes producen esos
/// mensajes y los excluye quien necesita saber qué se envió de verdad: un mensaje así no puede presentarse como enviado.
/// </summary>
public static class RemitentesSinEnvioReal
{
    /// <summary>
    /// Dominio reservado de los mensajes que escribe TALVEG en el hilo sin que salgan. Quien los excluya compara el dominio y no
    /// un buzón: el paquete automático usó otro buzón de este mismo dominio, y esos mensajes siguen guardados. Ningún envío real
    /// lo usa: su remitente es el buzón conectado.
    /// </summary>
    public const string DominioReservado = "@sistema.local";

    /// <summary>
    /// El paquete documental que se adjunta solo al hilo al crear una Visita (<c>PaqueteDocumentalVisitaService</c>). Es
    /// distinto del simulado a propósito: no lo escribió ninguna persona y el hilo debe dejarlo claro.
    /// </summary>
    public const string PaqueteAutomatico = "talveg-automatico" + DominioReservado;

    /// <summary>La respuesta sin buzón conectado, solo con <c>PermitirRemitenteSimulado</c> (datos de demostración).</summary>
    public const string Simulado = "equipo-cae@buzon-simulado.local";
}
