namespace CaeManager.Application.Inbound.ContratosAcceso.EvidenciasInbound;

/// <summary>
/// Si el servidor aplica por su cuenta las decisiones de validación cuya ventana de Deshacer ya pasó, sin esperar a que
/// alguien tenga abierta la validación. Apagado de serie.
/// </summary>
public static class AplicacionDecisionesEnServidor
{
    public const string Clave = "Inbound:Validacion:AplicarEnServidor";

    /// <summary>
    /// Mientras sea falso, la clave no enciende nada: ni el servicio de fondo arranca ni la pantalla promete que se aplica sola.
    /// Pasa a cierto en el cambio que complete las dos piezas que faltan: comprobar que la cuenta del autor no cambió de sello
    /// de seguridad desde que decidió, y cerrar a las 24 horas lo que ya no se puede aplicar.
    /// </summary>
    public static bool Completa => false;

    public static bool EstaHabilitada(string? valor) => bool.TryParse(valor, out var activa) && activa;
}
