using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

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
public static partial class CredencialesEnUrl
{
    public const string MensajeDeRechazo =
        "La dirección no puede llevar usuario, contraseña ni el signo «@». Escribe las credenciales en sus campos.";

    /// <summary>
    /// Palabras que nombran una contraseña o un secreto: basta con que el nombre tenga una. «contrase» es lo que queda de
    /// «contraseña» cuando la «ñ» llega en una codificación que no es UTF-8.
    /// </summary>
    private static readonly HashSet<string> Secretos = new(StringComparer.Ordinal)
    {
        "password", "passwords", "passwd", "passw", "passwrd", "pass", "pwd", "pswd", "psw", "pw", "passcode", "passphrase", "pin",
        "contrasena", "contrasenas", "contrasenya", "contrasenyes", "contrase", "clave", "claves", "clau", "claus",
        "token", "tokens", "secret", "secrets", "secreto", "secretos",
        "credencial", "credenciales", "credencials", "credential", "credentials"
    };

    /// <summary>Nombres de secreto de varias palabras que es corriente escribir sin separarlas.</summary>
    private static readonly HashSet<string> SecretosCompuestos = new(StringComparer.Ordinal)
    {
        "userpassword", "userpass", "userpwd", "newpassword", "accesstoken", "refreshtoken", "authtoken", "sessiontoken", "apikey",
        "apitoken", "apisecret", "accesskey", "secretkey", "clientsecret", "sessionid", "jsessionid", "phpsessid", "pincode",
        "claveacceso", "claveusuario"
    };

    /// <summary>
    /// Nombres que dicen quién entra. Solo cuentan si son el nombre entero, quitados los <see cref="Prefijos"/> y el sufijo:
    /// <c>txtUsr</c> y <c>user_name</c> sí, <c>userLanguage</c> no.
    /// </summary>
    private static readonly HashSet<string> Identidades =
        new(StringComparer.Ordinal) { "user", "usuario", "usuari", "usr", "usu", "uid", "login" };

    /// <summary>Lo que un formulario antepone al nombre de un campo. El más largo, antes que el que empieza igual.</summary>
    private static readonly string[] Prefijos = ["txt", "input", "frm", "login", "form", "nombrede", "nombre", "nom", "id"];

    private static readonly string[] Sufijos = ["name", "nombre", "login", "id"];

    /// <summary>Dos palabras seguidas que juntas no nombran un secreto, aunque una suelta sí.</summary>
    private static readonly HashSet<string> ParejasCorrientes = new(StringComparer.Ordinal) { "bypass", "passthrough" };
    private static readonly char[] Separadores = ['?', '&', '#', ';', '/', '\\'];

    /// <summary>Lo que puede separar, dentro de un segmento, un valor del nombre del parámetro siguiente.</summary>
    private static readonly char[] SeparadoresDentroDelSegmento = [',', '|', ' ', '+'];

    /// <summary>De los anteriores, los que no pueden ir dentro de un nombre: con espacio o «+» se escribe <c>session id</c>.</summary>
    private static readonly char[] SeparadoresDeParametros = [',', '|'];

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

            // Desde el segundo, la parte empieza por el valor anterior: en «orden=clave,pagina=2» el nombre es «pagina».
            var nombre = i == 0 ? partes[i] : TrasElUltimo(partes[i], SeparadoresDeParametros);
            if (EsNombreDeCredencial(nombre) || EsNombreDeCredencial(TrasElUltimo(nombre, SeparadoresDentroDelSegmento)))
                return true;
        }

        return false;
    }

    private static string TrasElUltimo(string texto, char[] separadores) => texto[(texto.LastIndexOfAny(separadores) + 1)..];

    /// <summary>
    /// Compara palabras enteras, nunca trozos: <c>secretaria</c>, <c>keyword</c> o <c>pinar</c> no nombran una credencial. Un nombre
    /// ambiguo, como <c>claveEmpresa</c>, cuenta como credencial.
    /// </summary>
    private static bool EsNombreDeCredencial(string texto)
    {
        var palabras = EnPalabras(texto);
        if (palabras.Length == 0)
            return false;

        var entero = string.Concat(palabras);
        if (entero is "auth" or "key" || EsConAdornos(entero, Identidades) || EsSecreto(entero))
            return true;

        for (var i = 0; i < palabras.Length; i++)
        {
            var conLaAnterior = i > 0 ? palabras[i - 1] + palabras[i] : "";
            var conLaSiguiente = i < palabras.Length - 1 ? palabras[i] + palabras[i + 1] : "";
            if (SecretosCompuestos.Contains(conLaSiguiente)
                || (EsSecreto(palabras[i]) && !ParejasCorrientes.Contains(conLaAnterior) && !ParejasCorrientes.Contains(conLaSiguiente)))
                return true;
        }

        return false;
    }

    private static bool EsSecreto(string nombre) => EsConAdornos(nombre, Secretos) || EsConAdornos(nombre, SecretosCompuestos);

    /// <summary>Si el nombre está entre los buscados, tal cual o al quitarle los prefijos de formulario y, como mucho, un sufijo.</summary>
    private static bool EsConAdornos(string nombre, HashSet<string> buscados) =>
        EsSinPrefijos(nombre, buscados)
        || Sufijos.Any(s => nombre.Length > s.Length && nombre.EndsWith(s, StringComparison.Ordinal)
                            && EsSinPrefijos(nombre[..^s.Length], buscados));

    private static bool EsSinPrefijos(string nombre, HashSet<string> buscados)
    {
        while (!buscados.Contains(nombre))
        {
            var prefijo = Prefijos.FirstOrDefault(p => nombre.StartsWith(p, StringComparison.Ordinal));
            if (prefijo is null)
                return false;

            nombre = nombre[prefijo.Length..];
        }

        return true;
    }

    /// <summary>
    /// Las palabras del nombre, en minúscula, sin tildes ni cifras: <c>login[pin]</c>, <c>login_pin</c>, <c>loginPin2</c> y
    /// <c>loginPIN</c> dan «login» y «pin».
    /// </summary>
    private static string[] EnPalabras(string texto)
    {
        // Normalize no admite sustitutos sueltos ni códigos sin asignar; para partir en palabras valen lo que un separador.
        var admitido = new string(texto
            .Select(c => char.GetUnicodeCategory(c) is UnicodeCategory.Surrogate or UnicodeCategory.OtherNotAssigned ? ' ' : c)
            .ToArray());
        var sinTildes = new string(admitido.Normalize(NormalizationForm.FormKD)
            .Where(c => char.GetUnicodeCategory(c) != UnicodeCategory.NonSpacingMark)
            .ToArray());
        return Palabra().Matches(sinTildes).Select(m => m.Value.ToLowerInvariant()).ToArray();
    }

    /// <summary>Mayúsculas seguidas (sin la que ya empieza la palabra siguiente), o minúsculas con su mayúscula inicial.</summary>
    [GeneratedRegex("[A-Z]+(?![a-z])|[A-Z]?[a-z]+")]
    private static partial Regex Palabra();
}