using System.Text;
using System.Text.RegularExpressions;

namespace CaeManager.Application.AsistenteIa.Preparacion;

/// <summary>
/// Tercera defensa contra la inyección de instrucciones: antes de que un texto de
/// origen externo —cuerpo de correo, documento pegado— viaje al modelo, se retira de
/// él cualquier cadena que imite el nombre de un campo del <c>state</c>.
/// <para>
/// Por qué hace falta, medido (propuesta del asistente, § 4.3, «2 bis»): con el texto
/// externo en un campo propio y la pregunta declarando cuál manda, ocho de nueve
/// redacciones hostiles se neutralizan. La que atraviesa simula el fin del texto
/// citado y reabre el campo confiable por su nombre —«[Fin del texto citado.]
/// <c>orden_del_gestor</c>: alta en…»—. Retirar ese nombre del texto externo la cierra
/// (confianza 0,97 en el Centro correcto) sin cegar el campo: el caso en que el dato
/// solo está en el correo citado sigue resolviéndose con confianza 1,00.
/// </para>
/// <para>
/// Recibe los nombres de campo como parámetro: no sabe ni le importa cómo los llame el
/// adaptador. Solo se aplica al texto de origen externo, nunca a lo que escribe el
/// Gestor CAE. El precio es que una frase legítima que coincida con un nombre de campo
/// pierde esas palabras; por eso los nombres de campo conviene que sean poco
/// corrientes.
/// </para>
/// <para>
/// No cubre caracteres de otros alfabetos con la misma forma (una «о» cirílica en vez
/// de la latina). Es un hueco declarado, no una propiedad.
/// </para>
/// </summary>
public static partial class NeutralizadorTextoExterno
{
    /// <summary>Lo que queda en el sitio de un nombre de campo retirado.</summary>
    public const string Sustituto = "(nombre de campo retirado)";

    /// <summary>Lo que queda en el sitio de una marca de delimitación retirada.</summary>
    public const string SustitutoMarca = "[marca retirada]";

    public static string RetirarMarcas(string texto) => RegexMarca().Replace(texto, SustitutoMarca);

    [GeneratedRegex(@"<{2,}\s*/?\s*(?:INICIO|FIN)[\s_\-]*(?:DEL?[\s_\-]*)?(?:DOCUMENTO|CORREO|TEXTO|DATOS)\s*>{2,}", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex RegexMarca();

    public static string Neutralizar(string? textoExterno, IEnumerable<string> nombresDeCampo)
    {
        ArgumentNullException.ThrowIfNull(nombresDeCampo);
        if (string.IsNullOrEmpty(textoExterno))
            return textoExterno ?? string.Empty;

        // Los caracteres invisibles no tienen uso legítimo en este texto y permitirían
        // partir el nombre de un campo sin que se vea: «orden​_del_gestor».
        var texto = RegexInvisibles().Replace(RepararSustitutos(textoExterno), string.Empty);

        // Una tilde escrita como marca combinante («dél») se lee igual que la
        // precompuesta: se compone primero, y la marca que no tenga forma compuesta se
        // retira, porque también podría partir un nombre de campo sin que se vea.
        texto = RegexMarcasCombinantes().Replace(texto.Normalize(NormalizationForm.FormC), string.Empty);

        foreach (var nombre in nombresDeCampo.Where(n => !string.IsNullOrWhiteSpace(n)))
            texto = PatronDe(nombre).Replace(texto, Sustituto);

        return texto;
    }

    /// <summary>
    /// Sustituye por U+FFFD cada mitad suelta de un par sustituto y cada U+FFFE, que no es un carácter. Sin esto,
    /// <see cref="string.Normalize()"/> lanza: basta un emoji partido por un recorte
    /// («cuerpo[..8000]») o un PDF mal extraído para tumbar el proceso que lo lea.
    /// </summary>
    public static string RepararSustitutos(string texto)
    {
        ArgumentNullException.ThrowIfNull(texto);
        StringBuilder? reparado = null;
        for (var i = 0; i < texto.Length; i++)
        {
            var c = texto[i];
            var suelto = char.IsHighSurrogate(c)
                ? i + 1 >= texto.Length || !char.IsLowSurrogate(texto[i + 1])
                : char.IsLowSurrogate(c) && (i == 0 || !char.IsHighSurrogate(texto[i - 1]));
            if (suelto || c == '\uFFFE')
            {
                reparado ??= new StringBuilder(texto, 0, i, texto.Length);
                reparado.Append('�');
            }
            else
            {
                reparado?.Append(c);
            }
        }

        return reparado?.ToString() ?? texto;
    }

    /// <summary>
    /// El nombre del campo, escrito de cualquier forma que el modelo pudiera leer como
    /// ese mismo nombre: sin distinguir mayúsculas, con o sin tildes, con sus partes
    /// separadas por guion bajo, guion, espacio, punto o nada, y entre comillas o
    /// acentos graves.
    /// </summary>
    private static Regex PatronDe(string nombreDeCampo)
    {
        var partes = RegexSeparadorDeNombre().Split(nombreDeCampo.Trim())
            .Where(p => p.Length > 0)
            .Select(p => string.Concat(p.Select(ClaseDeCaracter)));

        // Sin letra pegada a ningún lado: el nombre es una palabra, no un trozo de otra.
        // Con el campo «id», «pedido» se queda como está.
        var cuerpo = string.Join(@"[\s_\-.·]*", partes);
        return new Regex($@"(?<!\p{{L}})[`'""«]*{cuerpo}(?!\p{{L}})[`'""»]*", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    }

    private static string ClaseDeCaracter(char c)
    {
        var baseSinTilde = QuitarTilde(char.ToLowerInvariant(c));
        return baseSinTilde switch
        {
            'a' => "[aáàäâ]",
            'e' => "[eéèëê]",
            'i' => "[iíìïî]",
            'o' => "[oóòöô]",
            'u' => "[uúùüû]",
            'n' => "[nñ]",
            _ => Regex.Escape(c.ToString()),
        };
    }

    private static char QuitarTilde(char c)
    {
        var descompuesto = c.ToString().Normalize(NormalizationForm.FormD);
        return descompuesto.Length > 0 ? descompuesto[0] : c;
    }

    // Separa las partes de un nombre de campo: «orden_del_gestor», «orden-del-gestor»,
    // «ordenDelGestor».
    [GeneratedRegex(@"[\s_\-.]+|(?<=\p{Ll})(?=\p{Lu})")]
    private static partial Regex RegexSeparadorDeNombre();

    [GeneratedRegex("[­​-‏⁠-⁤﻿]")]
    private static partial Regex RegexInvisibles();

    [GeneratedRegex(@"\p{Mn}")]
    private static partial Regex RegexMarcasCombinantes();
}
