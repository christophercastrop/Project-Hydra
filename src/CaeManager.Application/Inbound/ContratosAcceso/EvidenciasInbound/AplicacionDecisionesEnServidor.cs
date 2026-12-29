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
    /// El código que las aplica está entero, con el sello de seguridad de quien decidió. Pasa a cierto en un cambio aparte, cuando
    /// la base ya tenga las columnas <c>SelloAutorSha256</c> y <c>OriginalFaltaDesdeUtc</c> y no quede en marcha ninguna versión
    /// anterior: esa guarda sus decisiones sin sello y cierra a las 24 h con su propia regla.
    /// </summary>
    public static bool Completa => false;

    public static bool EstaHabilitada(string? valor) => bool.TryParse(valor, out var activa) && activa;
}
