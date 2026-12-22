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
    /// Lo único que se busca como trozo, porque casi ninguna palabra corriente lo lleva dentro: <c>mypassword</c>,
    /// <c>passwordusuario</c>, <c>userpasswd</c>. La excepción conocida, <c>contrasentido</c>, se oculta.
    /// </summary>
    private static readonly string[] RaicesDeSecreto = ["password", "passwd", "passphrase", "contrasen"];

    /// <summary>
    /// Palabras que nombran una contraseña o un secreto: basta con que el nombre tenga una entera. «contrase» es lo que queda de
    /// «contraseña» cuando la «ñ» llega en una codificación que no es UTF-8.
    /// </summary>
    private static readonly HashSet<string> Secretos = new(StringComparer.Ordinal)
    {
        "passw", "passwrd", "pass", "pwd", "pswd", "psw", "pw", "passcode", "pin", "contrase", "clave", "claves", "clau", "claus",
        "tokens", "secret", "secrets", "secreto", "secretos",
        "credencial", "credenciales", "credencials", "credential", "credentials"
    };

    /// <summary>
    /// Nombres de secreto de varias palabras que es corriente escribir sin separarlas. «clave» no se busca como trozo ni como
    /// final de palabra por <c>enclave</c>, <c>autoclave</c> o <c>clavel</c>.
    /// </summary>
    private static readonly HashSet<string> SecretosCompuestos = new(StringComparer.Ordinal)
    {
        "userpass", "usuariopass", "mypass", "newpass", "oldpass", "userpwd", "usuariopwd", "mypwd", "newpwd", "oldpwd",
        "apikey", "accesskey", "secretkey", "apisecret", "clientsecret", "tokenacceso", "authkey", "privatekey", "userkey",
        "subscriptionkey",
        "sessionid", "jsessionid", "phpsessid", "pincode",
        "miclave", "tuclave", "suclave", "nuevaclave", "antiguaclave", "confirmarclave", "confirmaclave", "repetirclave",
        "repiteclave", "usuarioclave", "userclave", "claveacceso", "claveusuario", "clavesecreta", "claveprivada", "clavepersonal",
        "clavenueva", "claveactual", "claveanterior", "claveantigua", "clavetemporal", "claveweb", "claveportal"
    };

    /// <summary>
    /// Nombres que dicen quién entra. Solo cuentan si son el nombre entero, quitados los <see cref="Prefijos"/> y el sufijo:
    /// <c>txtUsr</c>, <c>j_username</c> y <c>user_name</c> sí, <c>userLanguage</c> no.
    /// </summary>
    private static readonly HashSet<string> Identidades =
        new(StringComparer.Ordinal) { "user", "usuario", "usuari", "usr", "usu", "uid", "login" };

    /// <summary>
    /// Lo que un formulario antepone al nombre de un campo («j» es de Java EE; «ctl», de WebForms). El más largo, antes que el que
    /// empieza igual.
    /// </summary>
    private static readonly string[] Prefijos =
        ["txt", "input", "frm", "login", "form", "nombrede", "nombre", "nom", "id", "ctl", "j"];

    private static readonly string[] Sufijos = ["name", "nombre", "login", "id"];

    /// <summary>Lo que separa en WebForms los contenedores del campo: <c>ctl00$MainContent$txtUsuario</c>.</summary>
    private static readonly char[] SeparadoresDeContenedor = ['$', ':'];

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
            var ultimo = TrasElUltimo(nombre, SeparadoresDentroDelSegmento);
            if (NombraUnSecreto(nombre) || NombraUnSecreto(ultimo) || NombraAQuienEntra(nombre))
                return true;

            // El primer nombre se conoce entero: «ordenar por usuario» no dice quién entra. En los demás no se sabe dónde acaba el
            // valor anterior («a=1 usuario=marta»), y cuenta lo último.
            if (NombraAQuienEntra(i == 0 ? TrasElUltimo(nombre, SeparadoresDeParametros) : ultimo))
                return true;
        }

        return false;
    }

    private static string TrasElUltimo(string texto, char[] separadores) => texto[(texto.LastIndexOfAny(separadores) + 1)..];

    /// <summary>
    /// Si el nombre es el de quien entra: entero, o lo que sigue al último contenedor. No basta con que lleve la palabra.
    /// </summary>
    private static bool NombraAQuienEntra(string nombre) =>
        EsConAdornos(string.Concat(EnPalabras(nombre)), Identidades)
        || EsConAdornos(string.Concat(EnPalabras(TrasElUltimo(nombre, SeparadoresDeContenedor))), Identidades);

    /// <summary>
    /// Compara palabras enteras, salvo las <see cref="RaicesDeSecreto"/>, que se buscan como trozo, y «token», que también vale como
    /// final de palabra, con sufijo o sin él (<c>cftoken</c>, <c>accesstokenid</c>). Así <c>secretaria</c>, <c>keyword</c>, <c>tokenizer</c> o <c>pinar</c> no nombran una
    /// credencial. Un nombre ambiguo, como <c>claveEmpresa</c>, cuenta como credencial.
    /// </summary>
    private static bool NombraUnSecreto(string texto)
    {
        var palabras = EnPalabras(texto);
        var entero = string.Concat(palabras);
        if (entero is "auth" or "key" || RaicesDeSecreto.Any(r => entero.Contains(r, StringComparison.Ordinal)) || EsSecreto(entero))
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

    private static bool EsSecreto(string nombre) =>
        Sufijos.Prepend("").Any(s => nombre.EndsWith("token" + s, StringComparison.Ordinal))
        || EsConAdornos(nombre, Secretos) || EsConAdornos(nombre, SecretosCompuestos);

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
