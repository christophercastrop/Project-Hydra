using System.Globalization;
using System.Text.RegularExpressions;

namespace CaeManager.Architecture.Tests.Soporte;

/// <summary>
/// Descartes baratos sobre el texto de un fuente de C#, para no pedirle a Roslyn un árbol del que ya se sabe que no
/// puede contener lo que se busca. Solo descartan: ante la duda responden que sí, y quien decide es el árbol sintáctico.
/// </summary>
internal static class PrefiltroDeFuentes
{
    private static readonly Regex DirectivaCondicional = new(@"#\s*(?:if|define|undef)", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    /// <summary>
    /// Si algún token del fuente puede valer <paramref name="nombre"/> o contenerlo. El valor de un token solo se aparta del
    /// texto escrito por un escape (<c>\u</c>, <c>\U</c>, <c>\x</c>) o por un carácter de formato, que el compilador quita de
    /// los identificadores: un fuente con cualquiera de ellos nunca se descarta.
    /// </summary>
    public static bool PuedeNombrar(string fuente, string nombre) =>
        fuente.Contains(nombre, StringComparison.Ordinal) || PuedeEscribirNombresDeOtraForma(fuente);

    /// <inheritdoc cref="PuedeNombrar(string, string)"/>
    public static bool PuedeNombrarAlguno(string fuente, IEnumerable<string> nombres) =>
        nombres.Any(n => fuente.Contains(n, StringComparison.Ordinal)) || PuedeEscribirNombresDeOtraForma(fuente);

    /// <summary>
    /// Si los símbolos de compilación pueden cambiar el árbol del fuente. Sin <c>#if</c>, <c>#define</c> ni <c>#undef</c>, el
    /// árbol de Debug, el de Release y el de sin símbolos son el mismo, y basta con uno.
    /// </summary>
    public static bool TieneCompilacionCondicional(string fuente) => DirectivaCondicional.IsMatch(fuente);

    private static bool PuedeEscribirNombresDeOtraForma(string fuente)
    {
        for (var i = 0; i < fuente.Length; i++)
        {
            var c = fuente[i];
            if (c == '\\' && i + 1 < fuente.Length && fuente[i + 1] is 'u' or 'U' or 'x')
                return true;
            // El primer carácter de formato es U+00AD.
            if (c >= '\u00AD' && char.GetUnicodeCategory(c) == UnicodeCategory.Format)
                return true;
        }

        return false;
    }
}
