using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;

namespace CaeManager.Infrastructure.AsistenteIa;

/// <summary>
/// Qué decisor usa el agente de la extensión: <c>AgenteExtension:Decisor</c> = <c>Claude</c> (por defecto) o <c>Guion</c>, que
/// no usa IA. Solo se mira con la función encendida en Development; en cualquier otro caso las rutas responden 404.
/// </summary>
public static class SeleccionDecisorAgenteExtension
{
    public const string ClaveActivo = "AgenteExtension:Activo";
    public const string ClaveDecisor = "AgenteExtension:Decisor";

    /// <summary>Apagado por defecto, y encendido solo cuenta en Development.</summary>
    public static bool EstaActivo(IConfiguration configuracion, IHostEnvironment entorno) =>
        entorno.IsDevelopment() && configuracion.GetValue(ClaveActivo, defaultValue: false);

    public static bool UsaGuion(IConfiguration configuracion, IHostEnvironment entorno) =>
        EstaActivo(configuracion, entorno) && configuracion[ClaveDecisor]?.Trim().ToLowerInvariant() switch
        {
            null or "" or "claude" => false,
            "guion" => true,
            _ => throw new InvalidOperationException($"{ClaveDecisor} solo admite «Claude» o «Guion»."),
        };
}