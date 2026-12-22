using System.Text.RegularExpressions;

namespace CaeManager.Application.Centros;

/// <summary>
/// Usuario y contraseña escritos dentro de la dirección de un portal (<c>https://usuario:clave@portal</c>). La dirección se
/// lee sin más y las credenciales tienen su lectura aparte, con clic y auditoría, así que no se admiten al guardar un canal
/// y se quitan al leer las que ya estuvieran guardadas.
/// </summary>
public static partial class CredencialesEnUrl
{
    private static readonly char[] FinDeAutoridad = ['/', '\\', '?', '#'];

    // Lo que precede a la autoridad. El navegador admite «http:usuario@host» y barras invertidas.
    [GeneratedRegex(@"^\s*(?:https?:[/\\]*|[a-z][a-z0-9+.\-]*:[/\\]{2,}|[/\\]{2,})?", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Esquema();

    public static bool Contiene(string? url) => Quitar(url) != url;

    /// <summary>La dirección sin usuario ni contraseña; la misma si no los lleva.</summary>
    public static string? Quitar(string? url)
    {
        if (url is null || !url.Contains('@'))
            return url;

        // El navegador descarta tabuladores y saltos de línea antes de interpretar la dirección.
        var limpia = url.Replace("\t", "").Replace("\r", "").Replace("\n", "");
        var inicio = Esquema().Match(limpia).Length;
        var fin = limpia.IndexOfAny(FinDeAutoridad, inicio);
        var autoridad = limpia[inicio..(fin < 0 ? limpia.Length : fin)];

        var arroba = autoridad.Contains('@') ? inicio + autoridad.LastIndexOf('@')
            // Una contraseña con «/», «?» o «#» sin codificar deja la arroba fuera de la autoridad: se nota en que lo que
            // sigue a «:» no es un puerto.
            : TienePuertoNoNumerico(autoridad) ? limpia.LastIndexOf('@')
            : -1;

        return arroba < inicio ? url : limpia.Remove(inicio, arroba - inicio + 1);
    }

    private static bool TienePuertoNoNumerico(string autoridad) =>
        !autoridad.StartsWith('[') && autoridad.IndexOf(':') is var dosPuntos and >= 0
        && autoridad[(dosPuntos + 1)..].Any(c => !char.IsAsciiDigit(c));
}
