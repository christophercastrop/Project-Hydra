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
        "usuari", "user", "passw", "passphrase", "passcode", "pwd", "contrase", "clave", "token", "secret", "credenc", "credent",
        "apikey", "accesskey", "sessionid"
    ];

    /// <summary>Nombres demasiado cortos para buscarlos como trozo.</summary>
    private static readonly HashSet<string> Nombres =
        new(StringComparer.Ordinal) { "pass", "psw", "pw", "pin", "usr", "usu", "uid", "login", "clau", "auth", "key" };

    /// <summary>Palabras corrientes que terminan en «pass» y no son una contraseña.</summary>
    private static readonly HashSet<string> PalabrasTerminadasEnPass =
        new(StringComparer.Ordinal) { "compass", "encompass", "bypass", "trespass", "surpass", "overpass", "underpass" };

    private static readonly char[] Separadores = ['?', '&', '#', ';', '/', '\\'];

    /// <summary>Lo que puede separar, dentro de un segmento, un valor del nombre del parámetro siguiente.</summary>
    private static readonly char[] SeparadoresDentroDelSegmento = [',', '|', ' ', '+'];

    /// <summary>Una dirección codificada más veces que estas no se sigue descodificando: se da por no mostrable.</summary>
    private const int MaximoDescodificaciones = 5;

    /// <summary>La dirección intacta, o <c>null</c> si puede llevar credenciales.</summary>
    public static string? Visible(string? url) => Contiene(url) ? null : url;

    /// <summary>
    /// Si la dirección lleva «@» en cualquier parte o un parámetro con nombre de credencial. Se mira tal cual y descodificada
    /// (<c>%40</c>, <c>pass%77ord</c>), hasta <see cref="MaximoDescodificaciones"/> veces; si aún queda algo codificado, se da por
    /// que las lleva.
    /// </summary>
    public static bool Contiene(string? url)
    {
        if (url is null)
            return false;

        var actual = url;
        for (var vuelta = 0; vuelta <= MaximoDescodificaciones; vuelta++)
        {
            if (actual.Contains('@') || actual.Split(Separadores).Any(LlevaParametroDeCredencial))
                return true;

            var descodificada = Uri.UnescapeDataString(actual);
            if (descodificada == actual)
                return false;

            actual = descodificada;
        }

        return true;
    }

    /// <summary>
    /// Mira cada <c>nombre=valor</c> del segmento, no solo el primero (<c>a=1,password=x</c>, <c>q=password=x</c>). Un «=» final
    /// sin nada detrás solo cuenta para el primer nombre: en los demás suele ser el relleno de un valor en Base64.
    /// </summary>
    private static bool LlevaParametroDeCredencial(string segmento)
    {
        var partes = segmento.Split('=');
        var ultimaConTexto = Array.FindLastIndex(partes, p => p.Length > 0);
        for (var i = 0; i < partes.Length - 1; i++)
        {
            if (i > 0 && i >= ultimaConTexto)
                break;

            if (EsNombreDeCredencial(partes[i])
                || EsNombreDeCredencial(partes[i][(partes[i].LastIndexOfAny(SeparadoresDentroDelSegmento) + 1)..]))
                return true;
        }

        return false;
    }

    private static bool EsNombreDeCredencial(string texto)
    {
        var nombre = new string(texto.Where(char.IsAsciiLetterOrDigit).Select(char.ToLowerInvariant).ToArray());
        if (Nombres.Contains(nombre) || Raices.Any(r => nombre.Contains(r, StringComparison.Ordinal)))
            return true;

        var palabra = UltimaPalabra(texto);
        return palabra is "pw" or "psw"
            || (palabra.EndsWith("pass", StringComparison.Ordinal) && !PalabrasTerminadasEnPass.Contains(palabra));
    }

    /// <summary>La última palabra del nombre, en minúscula: <c>login[pass]</c>, <c>login_pass</c> y <c>txtPass</c> dan «pass».</summary>
    private static string UltimaPalabra(string texto)
    {
        var fin = texto.Length;
        while (fin > 0 && !char.IsAsciiLetterOrDigit(texto[fin - 1]))
            fin--;

        var inicio = fin;
        while (inicio > 0 && char.IsAsciiLetterOrDigit(texto[inicio - 1])
               && !(inicio < fin && char.IsAsciiLetterUpper(texto[inicio]) && char.IsAsciiLetterLower(texto[inicio - 1])))
            inicio--;

        return texto[inicio..fin].ToLowerInvariant();
    }
}
