using System.Security.Claims;
using CaeManager.Infrastructure.Identity;
using CaeManager.Web.Services;
using Microsoft.Extensions.Caching.Memory;

namespace CaeManager.Web.Features.Inbound.TenantTec.Servicios;

/// <summary>
/// La ventana del primer acceso puede responder a la autorización única con «Quién lee mis documentos» ya pintada debajo. Este
/// aviso, dentro del circuito, le dice que vuelva a leer. Lo que se enseña sale siempre de la consulta.
/// </summary>
public sealed class AvisoAutorizacionUnica(IMemoryCache? memoria = null)
{
    // Solo recuerda la presentación. La clave no sale del servidor ni contiene datos de la Empresa.
    internal sealed record SesionDeCuenta(Guid Usuario, Guid Sesion, Guid TenantPropietario);
    internal sealed record Oferta(SesionDeCuenta Cuenta, string Version);

    internal static SesionDeCuenta? IdentificarSesion(ClaimsPrincipal? cuenta, Guid? tenant) =>
        cuenta?.Identity?.IsAuthenticated == true && tenant is { } propietario && propietario != Guid.Empty
        && Guid.TryParse(cuenta.FindFirst(ClaimTypes.NameIdentifier)?.Value, out var usuario) && usuario != Guid.Empty
        && SignInManagerCuentaDesactivada.LeerSid(cuenta) is { } sesion
            ? new SesionDeCuenta(usuario, sesion, propietario) : null;

    internal Oferta? Identificar(ClaimsPrincipal? cuenta, Guid? tenant, string version) =>
        memoria is not null && IdentificarSesion(cuenta, tenant) is { } sesion ? new Oferta(sesion, version) : null;

    internal bool EstaAplazada(Oferta oferta) => memoria?.Get<bool>(oferta) == true;

    internal void Aplazar(Oferta oferta) =>
        memoria?.Set(oferta, true, new MemoryCacheEntryOptions()
            .SetSize(1).SetAbsoluteExpiration(CaducidadSesion.DuracionMaxima));

    public event Action? PudoCambiar;

    public void Avisar() => PudoCambiar?.Invoke();

    /// <summary>La ventana del primer acceso está guardando una respuesta: mientras tanto, la página no abre la otra vía.</summary>
    public bool EnvioEnCurso { get; private set; }

    public event Action? CambioElEnvio;

    public void MarcarEnvio(bool enCurso)
    {
        if (EnvioEnCurso == enCurso)
            return;
        EnvioEnCurso = enCurso;
        CambioElEnvio?.Invoke();
    }
}
