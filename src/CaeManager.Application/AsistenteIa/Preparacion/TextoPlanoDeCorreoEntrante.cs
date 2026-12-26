using System.Net;
using System.Text.RegularExpressions;

namespace CaeManager.Application.AsistenteIa.Preparacion;

/// <summary>
/// El cuerpo de un mensaje entrante llega como HTML: «12345678&amp;nbsp;Z» o
/// «12&lt;b&gt;345&lt;/b&gt;678Z» esconderían el documento al enmascarador.
/// </summary>
public static partial class TextoPlanoDeCorreoEntrante
{
    /// <summary>Lo que se analiza del HTML bruto de un mensaje, que puede pesar un mebibyte.</summary>
    public const int TopeDelHtmlBruto = 200_000;

    private const int TopeParaBuscarNombres = 100_000;

    // Costuras: lo que queda en el sitio de cada etiqueta en ConCosturas. Son caracteres de uso
    // privado, que ni la normalización Unicode ni NeutralizadorTextoExterno tocan.
    internal const char CosturaDeEtiqueta = '\uE000';
    internal const char CosturaDeEtiquetaEscapada = '\uE001';
    internal const char CosturaDeInvisible = '\uE002';
    internal const char CosturaDeBloque = '\uE003';

    internal static bool EsCostura(char c) => c is >= CosturaDeEtiqueta and <= CosturaDeBloque;

    /// <summary>Las etiquetas de bloque pasan a espacio, las demás se quitan y las entidades se decodifican.</summary>
    public static string De(string texto)
    {
        if (string.IsNullOrEmpty(texto))
            return texto ?? string.Empty;

        try
        {
            return Convertir(texto);
        }
        catch (RegexMatchTimeoutException)
        {
            // Un correo hecho para hacer lento el análisis (cientos de miles de «<a» sin
            // «>»): sin etiquetas que interpretar, los ángulos se quitan y las entidades
            // se decodifican igual. Es peor texto, pero no tumba la ingesta del correo.
            return WebUtility.HtmlDecode(WebUtility.HtmlDecode(texto.Replace('<', ' ').Replace('>', ' ')));
        }
    }

    /// <summary>
    /// Igual que <see cref="De"/>, pero donde había una etiqueta en línea queda una costura en vez de
    /// nada: solo con el HTML no se sabe si separaba dos palabras o partía una, y
    /// <see cref="EnmascaradorIdentificadores.EnmascararConCosturas"/> prueba las lecturas posibles.
    /// <para>
    /// Con <c>Cortado</c>, el HTML pasaba de <see cref="TopeDelHtmlBruto"/> y el final del texto puede ser
    /// medio identificador. Si el análisis agota su plazo, lanza <see cref="RegexMatchTimeoutException"/>.
    /// </para>
    /// </summary>
    public static (string Texto, bool Cortado) ConCosturas(string? html)
    {
        var bruto = html ?? string.Empty;
        // Una imagen incrustada pesa más que todo el texto del mensaje: que no gaste el tope.
        if (bruto.Length > TopeDelHtmlBruto)
            bruto = RegexImagenIncrustada().Replace(bruto, " ");
        var cortado = bruto.Length > TopeDelHtmlBruto;
        var texto = RegexCostura().Replace(cortado ? bruto[..TopeDelHtmlBruto] : bruto, " ");

        texto = RegexBloqueNoVisible().Replace(texto, Costura(CosturaDeInvisible));
        if (cortado)
            texto = QuitarEtiquetaSinCerrar(texto);
        texto = RegexEtiquetaDeBloque().Replace(texto, " ");
        texto = RegexOtroBloque().Replace(texto, Costura(CosturaDeBloque));
        texto = RegexEtiquetaConCosturas().Replace(texto, Costura(CosturaDeEtiqueta));
        texto = Decodificar(RegexOtraMarca().Replace(texto, Costura(CosturaDeInvisible)));

        // «612&lt;b&gt;345…»: el HTML citado como texto también lleva etiquetas. Aquí los ángulos también los pudo
        // escribir la persona («plazo &lt; tres días»), así que solo cuentan las etiquetas que existen.
        texto = RegexBloqueNoVisible().Replace(texto, Costura(CosturaDeInvisible));
        texto = RegexBloqueEscapado().Replace(texto, " ");
        texto = RegexOtroBloqueEscapado().Replace(texto, Costura(CosturaDeBloque));
        texto = RegexEtiquetaEscapada().Replace(texto, Costura(CosturaDeEtiquetaEscapada));
        texto = RegexEtiquetaDentroDePalabra().Replace(texto, Costura(CosturaDeEtiquetaEscapada));

        return (Decodificar(Decodificar(texto), conCosturas: true), cortado);
    }

    /// <summary>
    /// El texto entero de un mensaje, para buscar en él los nombres que menciona sin que salga de TALVEG. Va leído de las
    /// dos maneras posibles, con cada etiqueta separando dos palabras y partiendo una: un nombre que solo aparece en una
    /// de ellas también cuenta. Nulo si es demasiado largo para leerlo entero, porque faltarían nombres.
    /// </summary>
    public static string? ParaBuscarNombres(string html)
    {
        var (texto, cortado) = ConCosturas(html);
        if (cortado || texto.Length > TopeParaBuscarNombres)
            return null;

        // Al separar se conserva lo que venía escapado: un nombre entre ángulos lo pudo escribir la persona.
        var separado = Decodificar(Decodificar(RegexEtiqueta().Replace(RegexBloqueNoVisible().Replace(html, " "), " ")));
        var unido = RegexCostura().Replace(texto.Replace(CosturaDeBloque, ' '), string.Empty);
        return $"{EnUnaLinea(separado)}\n{EnUnaLinea(unido)}";

        // El HTML parte las líneas donde quiere: un salto dentro de un nombre es un espacio.
        static string EnUnaLinea(string lectura) => ColapsarEspacios(lectura).Replace('\n', ' ');
    }

    /// <summary>
    /// Deja en un solo espacio —o salto de línea, si lo había— cada tramo de espacio en blanco. Las
    /// costuras del tramo sobran: ese espacio ya separa en cualquier lectura.
    /// </summary>
    public static string ColapsarEspacios(string texto) =>
        RegexEspacioOCosturas().Replace(texto, m =>
            m.Value.Contains('\n') ? "\n" : m.Value.All(EsCostura) ? m.Value : " ");

    private static string Convertir(string texto)
    {
        // Comentarios, <style>, <script> y <head> no son texto del mensaje: gastarían el
        // tope de longitud y, un comentario entre cifras, esconderían el documento.
        var sinInvisibles = RegexBloqueNoVisible().Replace(texto, " ");
        var sinBloques = RegexEtiquetaDeBloque().Replace(sinInvisibles, " ");
        var sinEtiquetas = RegexEtiqueta().Replace(sinBloques, string.Empty);
        // Dos decodificaciones: «12&amp;nbsp;345678Z» llega como «&nbsp;» literal tras la primera.
        return WebUtility.HtmlDecode(WebUtility.HtmlDecode(sinEtiquetas)).Replace('\u00A0', ' ');
    }

    // El corte pudo caer dentro de una etiqueta, de un comentario o de un <style>: lo que queda de
    // ellos no es texto del mensaje.
    private static string QuitarEtiquetaSinCerrar(string texto)
    {
        var invisible = RegexInvisibleSinCerrar().Match(texto);
        if (invisible.Success)
            texto = texto[..invisible.Index];
        var sinCerrar = texto.IndexOf('<', texto.LastIndexOf('>') + 1);
        return sinCerrar < 0 ? texto : texto[..sinCerrar];
    }

    // Una entidad partida por una etiqueta («&nb<b></b>sp;») se junta para poder decodificarla, y el
    // carácter queda entre costuras: puede ser parte de la palabra o no serlo. Lo mismo, con
    // conCosturas, para una entidad entera que venía escapada varias veces.
    private static string Decodificar(string texto, bool conCosturas = false) =>
        WebUtility.HtmlDecode(RegexEntidad().Replace(texto, m =>
        {
            var entidad = RegexCostura().Replace(m.Value, string.Empty);
            if (WebUtility.HtmlDecode(entidad) == entidad || (!conCosturas && entidad.Length == m.Length))
                return m.Value;
            var costura = m.Value.FirstOrDefault(EsCostura, CosturaDeEtiqueta);
            return $"{costura}{entidad}{costura}";
        }));

    private static string Costura(char c) => c.ToString();

    private const string Bloques = "td|th|tr|p|div|br|li|ul|ol|table|tbody|thead|h[1-6]|blockquote";

    private const string OtrosBloques =
        "hr|address|article|aside|caption|center|dd|details|dl|dt|fieldset|figcaption|figure|footer|form|header|legend|main|menu|nav|option|pre|section|summary|tfoot";

    private const string Costuras = @"[\uE000-\uE003]*";

    // Cerrada justo detrás del nombre o con algún atributo: «<a las 9>» es texto.
    private const string FinDeEtiquetaEscapada = @"(?:[\s\uE000-\uE003]*/?|[\s\uE000-\uE003]+[^<>=]*=[^<>]*)>";

    // Una etiqueta que no está en las listas también cuenta si parte una palabra: «612&lt;bdi&gt;345».
    [GeneratedRegex(@"(?<=[\w.@%+\-]" + Costuras + @")</?[\s\uE000-\uE003]*[a-zA-Z][^<>]{0,200}>(?=" + Costuras + @"[\w.@%+\-])", RegexOptions.None, 1000)]
    private static partial Regex RegexEtiquetaDentroDePalabra();

    [GeneratedRegex(@"<!--.*?-->|<!\[CDATA\[.*?\]\]>|<\s*(style|script|head)\b[^>]*>.*?<\s*/\s*\1\s*>", RegexOptions.IgnoreCase | RegexOptions.Singleline, 1000)]
    private static partial Regex RegexBloqueNoVisible();

    [GeneratedRegex(@"<!--|<\s*(?:style|script)\b", RegexOptions.IgnoreCase, 1000)]
    private static partial Regex RegexInvisibleSinCerrar();

    [GeneratedRegex(@"</?\s*(?:" + Bloques + @")\b[^>]*>", RegexOptions.IgnoreCase, 1000)]
    private static partial Regex RegexEtiquetaDeBloque();

    // Separa el texto visible y admite también la lectura unida al buscar identificadores.
    [GeneratedRegex(@"</?\s*(?:" + OtrosBloques + @")\b[^>]*>", RegexOptions.IgnoreCase, 1000)]
    private static partial Regex RegexOtroBloque();

    [GeneratedRegex(@"</?" + Costuras + "(?:" + Bloques + ")" + FinDeEtiquetaEscapada, RegexOptions.IgnoreCase, 1000)]
    private static partial Regex RegexBloqueEscapado();

    [GeneratedRegex(@"</?" + Costuras + "(?:" + OtrosBloques + ")" + FinDeEtiquetaEscapada, RegexOptions.IgnoreCase, 1000)]
    private static partial Regex RegexOtroBloqueEscapado();

    [GeneratedRegex(@"</?" + Costuras + "(?:a|abbr|acronym|b|bdi|bdo|big|cite|code|del|dfn|em|font|i|img|ins|kbd|label|mark|nobr|o:p|q|s|samp|small|span|strike|strong|sub|sup|time|tt|u|var|wbr)"
        + FinDeEtiquetaEscapada, RegexOptions.IgnoreCase, 1000)]
    private static partial Regex RegexEtiquetaEscapada();

    [GeneratedRegex(@"</?\s*[a-zA-Z][^>]*>", RegexOptions.None, 1000)]
    private static partial Regex RegexEtiqueta();

    // La misma, cuando dentro de los ángulos ya se ha sustituido algo: «<<!-- -->b>».
    [GeneratedRegex(@"</?[\s\uE000-\uE003]*[a-zA-Z][^>]*>", RegexOptions.None, 1000)]
    private static partial Regex RegexEtiquetaConCosturas();

    [GeneratedRegex(@"data:[a-z]+/[a-z0-9.+\-]+;base64,[a-z0-9+/=]*", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 1000)]
    private static partial Regex RegexImagenIncrustada();

    // Lo que queda entre ángulos sin ser una etiqueta: «<!DOCTYPE …>», «<?xml …>», «<![endif]>».
    [GeneratedRegex(@"<[^>]*>", RegexOptions.None, 1000)]
    private static partial Regex RegexOtraMarca();

    [GeneratedRegex(@"[\uE000-\uE003]", RegexOptions.None, 1000)]
    private static partial Regex RegexCostura();

    [GeneratedRegex(@"[\s\uE000-\uE003]+", RegexOptions.None, 1000)]
    private static partial Regex RegexEspacioOCosturas();

    [GeneratedRegex(@"&[#\w\s+\uE000-\uE003]{1,80};", RegexOptions.None, 1000)]
    private static partial Regex RegexEntidad();
}
