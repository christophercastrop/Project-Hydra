using System.Net;
using System.Text.RegularExpressions;

namespace CaeManager.Application.AsistenteIa.Preparacion;

/// <summary>
/// El cuerpo de un mensaje llega como HTML: «12345678&amp;nbsp;Z» o «12&lt;b&gt;345&lt;/b&gt;678Z»
/// esconderían el documento al enmascarador. Las etiquetas de bloque pasan a espacio,
/// las demás se quitan y las entidades se decodifican.
/// </summary>
public static partial class TextoPlanoDeCorreo
{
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

    [GeneratedRegex(@"<!--.*?-->|<!\[CDATA\[.*?\]\]>|<\s*(style|script|head)\b[^>]*>.*?<\s*/\s*\1\s*>", RegexOptions.IgnoreCase | RegexOptions.Singleline, 1000)]
    private static partial Regex RegexBloqueNoVisible();

    [GeneratedRegex(@"</?\s*(?:td|th|tr|p|div|br|li|ul|ol|table|tbody|thead|h[1-6]|blockquote)\b[^>]*>", RegexOptions.IgnoreCase, 1000)]
    private static partial Regex RegexEtiquetaDeBloque();

    [GeneratedRegex(@"</?\s*[a-zA-Z][^>]*>", RegexOptions.None, 1000)]
    private static partial Regex RegexEtiqueta();
}
