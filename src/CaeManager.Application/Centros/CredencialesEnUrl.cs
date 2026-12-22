namespace CaeManager.Application.Centros;

/// <summary>
/// Usuario y contraseña escritos dentro de la dirección de un portal (<c>https://usuario:clave@portal</c>,
/// <c>https://portal/login?password=clave</c>). La dirección se lee sin más y las credenciales tienen su lectura aparte, con
/// clic y auditoría, así que una dirección que pueda llevarlas no se admite al guardar un canal y no sale al leerlo.
/// <para>
/// Falla cerrado: ante la duda se oculta entera. Nunca se recorta ni se reconstruye una dirección, porque el navegador y el
/// recorte pueden no estar de acuerdo sobre dónde acaba la clave y dónde empieza el portal. Por eso también queda oculta una
/// dirección legítima con «@» en la ruta (<c>https://portal/correo/ana@empresa</c>).
/// </para>
/// </summary>
public static class CredencialesEnUrl
{
    public const string MensajeDeRechazo =
        "La dirección no puede llevar usuario, contraseña ni el signo «@». Escribe las credenciales en sus campos.";

    /// <summary>Trozos que delatan el nombre de una credencial, ya reducido a letras y cifras ASCII en minúscula.</summary>
    private static readonly string[] Raices =
    [
        "usuari", "user", "passw", "passphrase", "pwd", "contrase", "clave", "token", "secret", "credenc", "credent", "apikey",
        "accesskey", "sessionid"
    ];

    /// <summary>Nombres demasiado cortos para buscarlos como trozo.</summary>
    private static readonly HashSet<string> Nombres =
        new(StringComparer.Ordinal) { "pass", "psw", "pin", "usr", "uid", "login", "clau", "auth", "key" };

    private static readonly char[] Separadores = ['?', '&', '#', ';', '/', '\\'];

    /// <summary>La dirección intacta, o <c>null</c> si puede llevar credenciales.</summary>
    public static string? Visible(string? url) => Contiene(url) ? null : url;

    /// <summary>
    /// Si la dirección lleva «@» en cualquier parte o un parámetro con nombre de credencial. Se mira tal cual y descodificada
    /// (<c>%40</c>, <c>pass%77ord</c>), las veces que esté codificada.
    /// </summary>
    public static bool Contiene(string? url)
    {
        for (var actual = url; actual is not null;)
        {
            if (actual.Contains('@') || actual.Split(Separadores).Any(EsParametroDeCredencial))
                return true;

            var descodificada = Uri.UnescapeDataString(actual);
            if (descodificada == actual)
                return false;

            actual = descodificada;
        }

        return false;
    }

    private static bool EsParametroDeCredencial(string segmento)
    {
        var igual = segmento.IndexOf('=');
        if (igual < 0)
            return false;

        var nombre = new string(segmento[..igual].Where(char.IsAsciiLetterOrDigit).Select(char.ToLowerInvariant).ToArray());
        return Nombres.Contains(nombre) || Raices.Any(r => nombre.Contains(r, StringComparison.Ordinal));
    }
}
