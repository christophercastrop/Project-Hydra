using System.Threading.RateLimiting;
using Microsoft.AspNetCore.DataProtection;

namespace CaeManager.Web.Services;

/// <summary>
/// Límite de ritmo del agente de la extensión (política <c>ExtensionAgente</c>), con cupo aparte del de la entrega de
/// archivos: cada paso puede costar una llamada al proveedor de IA. Reparte por usuario y sesión, como
/// <see cref="LimitadorEntregaExtension"/>, de quien reutiliza la partición.
/// </summary>
public static class LimitadorAgenteExtension
{
    public const string Politica = "ExtensionAgente";

    public static RateLimitPartition<string> ParticionPorUsuario(
        HttpContext contexto, int limitePorMinuto, IDataProtectionProvider dataProtectionProvider) =>
        LimitadorEntregaExtension.ParticionPorUsuario(contexto, limitePorMinuto, dataProtectionProvider);
}