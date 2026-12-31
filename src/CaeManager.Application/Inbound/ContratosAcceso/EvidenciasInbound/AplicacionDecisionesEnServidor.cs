using CaeManager.Application.Inbound.ContratosAcceso.Informes;

namespace CaeManager.Application.Inbound.ContratosAcceso.EvidenciasInbound;

/// <summary>
/// Si el servidor aplica por su cuenta las decisiones de validación cuya ventana de Deshacer ya pasó, sin esperar a que
/// alguien tenga abierta la validación. Apagado de serie.
/// </summary>
public sealed class AplicacionDecisionesEnServidor(Func<string?> leerDespliegue, Func<string, string?> leer)
{
    public const string Clave = "Inbound:Validacion:AplicarEnServidor";

    private readonly DisponibilidadColaInicioInbound _cola = new(() => leer(DisponibilidadColaInicioInbound.Clave));
    private readonly Func<string?> _leerOpcion = () => leer(Clave);

    /// <summary>Requiere el esquema con sello de autor y marca de ausencia en todas las ranuras.</summary>
    public static bool Completa => true;

    /// <summary>Solo una ranura que arrancó en staging puede activar el servicio.</summary>
    public bool Disponible { get; } = Completa && leerDespliegue() == "staging";

    // Si una recarga introduce otro identificador o deja orígenes en conflicto, se detienen los nuevos envíos.
    public bool Encendida => Disponible && EstaHabilitada(_leerOpcion()) && _cola.Habilitada && leerDespliegue() == "staging";

    public static bool EstaHabilitada(string? valor) => bool.TryParse(valor, out var activa) && activa;
}
