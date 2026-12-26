namespace CaeManager.Application.Inbound.ContratosAcceso.EvidenciasInbound;

/// <summary>
/// Si el servidor aplica por su cuenta las decisiones de validación cuya ventana de Deshacer ya pasó, sin esperar a que
/// alguien tenga abierta la validación. Apagado de serie.
/// </summary>
public static class AplicacionDecisionesEnServidor
{
    public const string Clave = "Inbound:Validacion:AplicarEnServidor";

    public static bool EstaHabilitada(string? valor) => bool.TryParse(valor, out var activa) && activa;
}
