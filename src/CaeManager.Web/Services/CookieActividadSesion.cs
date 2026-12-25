using System.Security.Cryptography;
using System.Text.Json;
using CaeManager.Domain.Configuracion;
using CaeManager.Infrastructure.Identity;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.DataProtection;

namespace CaeManager.Web.Services;

/// <summary>
/// Una señal puede terminar después de un cambio de credencial, incluso desde otra pestaña.
/// La única cookie que puede escribir es la marca protegida de actividad. Carece de principal
/// y solo cuenta junto al ticket de la misma sesión.
/// </summary>
internal sealed class CookieActividadSesion(CookieAuthenticationOptions opciones, bool aplicacion = true) : ICookieManager
{
    private const string Nombre = "Talveg.ActividadSesion";
    private readonly ICookieManager _original = opciones.CookieManager ?? new ChunkingCookieManager();
    private static readonly object Senal = new();
    private static readonly object MarcaLeida = new();
    private sealed record Marca(Guid Sid, DateTimeOffset Inicio, DateTimeOffset Momento, int Minutos);

    private static IDataProtector Protector(CookieAuthenticationOptions opciones) =>
        opciones.DataProtectionProvider!.CreateProtector("Talveg.ActividadSesion.v1", opciones.Cookie.Name!);

    internal static void Anotar(CookieValidatePrincipalContext contexto, Guid sid, DateTimeOffset inicio,
        DateTimeOffset ahora, TimeSpan plazo)
    {
        var marca = new Marca(sid, inicio, ahora, (int)plazo.TotalMinutes);
        var cookie = contexto.Options.Cookie;
        contexto.Response.Cookies.Append(Nombre,
            Protector(contexto.Options).Protect(JsonSerializer.Serialize(marca)), cookie.Build(contexto.HttpContext));
    }

    internal static void BorrarAlSalir(CookieSigningOutContext contexto)
    {
        if (!contexto.HttpContext.Items.ContainsKey(Senal) && !CaducidadSesion.EsPostDeActividad(contexto.Request))
            contexto.Response.Cookies.Delete(Nombre, contexto.Options.Cookie.Build(contexto.HttpContext));
    }

    internal static DateTimeOffset? Leer(CookieValidatePrincipalContext contexto, Guid? sid, ref TimeSpan plazo)
    {
        if (contexto.HttpContext.Items[MarcaLeida] is not Marca marca || marca.Sid != sid)
            return null;

        // La última señal también pudo recoger un cambio del plazo del Tenant. Un plazo que hoy no
        // sería válido no se aplica: rige el del principal.
        if (marca.Momento > contexto.Properties.IssuedUtc && ParametroSistema.MinutosInactividadSesionValidos(marca.Minutos))
            plazo = TimeSpan.FromMinutes(marca.Minutos);
        return marca.Momento;
    }

    public string? GetRequestCookie(HttpContext context, string key)
    {
        // Conservar la decisión incluso si las páginas de estado reejecutan el POST en otra ruta.
        if (CaducidadSesion.EsPostDeActividad(context.Request))
            context.Items[Senal] = true;

        var valor = _original.GetRequestCookie(context, key);
        if (!aplicacion || valor is null || context.Request.Cookies[Nombre] is not { } protegida)
            return valor;

        Marca? marca;
        try
        {
            marca = JsonSerializer.Deserialize<Marca>(Protector(opciones).Unprotect(protegida));
        }
        catch (CryptographicException)
        {
            return valor;
        }

        var ahora = opciones.TimeProvider!.GetUtcNow();
        if (marca is null || marca.Momento > ahora || ahora - marca.Momento >= CaducidadSesion.VidaCookie)
            return valor;
        context.Items[MarcaLeida] = marca;

        // El manejador comprueba ExpiresUtc ANTES de OnValidatePrincipal. Si durante ocho horas
        // solo hubo señales, aplicar en la lectura el mismo deslizamiento que antes hacía la señal.
        // No adelantar IssuedUtc (revalidación del sello), ni cambiar el principal ni el inicio.
        if (ahora - marca.Inicio < CaducidadSesion.VidaCookie)
            return valor;
        var ticket = opciones.TicketDataFormat.Unprotect(valor);
        if (ticket is null || SignInManagerCuentaDesactivada.LeerSid(ticket.Principal) != marca.Sid
            || ticket.Properties.AllowRefresh == false
            || ticket.Properties.ExpiresUtc is not { } vence || vence >= ahora
            || vence - ticket.Properties.IssuedUtc != CaducidadSesion.VidaCookie)
            return valor;
        ticket.Properties.ExpiresUtc = marca.Momento + CaducidadSesion.VidaCookie;
        return opciones.TicketDataFormat.Protect(ticket);
    }

    public void AppendResponseCookie(HttpContext context, string key, string? value, CookieOptions options)
    {
        if (!context.Items.ContainsKey(Senal))
            _original.AppendResponseCookie(context, key, value, options);
    }

    public void DeleteCookie(HttpContext context, string key, CookieOptions options)
    {
        if (!context.Items.ContainsKey(Senal))
            _original.DeleteCookie(context, key, options);
    }
}
