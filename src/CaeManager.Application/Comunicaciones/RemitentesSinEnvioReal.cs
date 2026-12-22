namespace CaeManager.Application.Comunicaciones;

/// <summary>
/// Remitentes de los mensajes salientes que se guardan en un hilo pero no salen de TALVEG. Los escriben quienes producen esos
/// mensajes y los excluye quien necesita saber qué se envió de verdad: un mensaje así no puede presentarse como enviado.
/// </summary>
public static class RemitentesSinEnvioReal
{
    /// <summary>
    /// El paquete documental que se adjunta solo al hilo al crear una Visita (<c>PaqueteDocumentalVisitaService</c>). Es
    /// distinto del simulado a propósito: no lo escribió ninguna persona y el hilo debe dejarlo claro.
    /// </summary>
    public const string PaqueteAutomatico = "talveg-automatico@sistema.local";

    /// <summary>La respuesta sin buzón conectado, solo con <c>PermitirRemitenteSimulado</c> (datos de demostración).</summary>
    public const string Simulado = "equipo-cae@buzon-simulado.local";
}
