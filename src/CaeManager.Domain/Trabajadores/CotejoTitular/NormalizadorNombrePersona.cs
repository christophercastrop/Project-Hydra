using System.Globalization;
using System.Text;

namespace CaeManager.Domain.Trabajadores.CotejoTitular;

/// <summary>
/// Normaliza el nombre de una persona (nombre de pila y apellidos) para el cotejo determinista del titular de un
/// documento frente al Trabajador (<see cref="CotejoTitularTrabajador"/>). Pieza común de Trabajadores (IN-1): la usan
/// la alerta de titular de la Revisión IA de Outbound (<see cref="CaeManager.Domain.Documentos.CotejoTitularDocumento"/>) y la validación
/// de evidencias de Inbound.
///
/// <para>Reglas:</para>
/// <list type="bullet">
/// <item>Mayúsculas y sin tildes ni otros diacríticos (Á→A, Ñ→N, Ç→C).</item>
/// <item>ß→SS. Ä, Ö y Ü tienen dos formas que casan: la transliterada (AE, OE, UE, la de la zona legible por máquina)
/// y la que solo quita la diéresis (A, O, U). «Müller» casa con «MUELLER» y con «MULLER»; en cambio, «MUELLER» y
/// «MULLER» escritos los dos sin diéresis no casan entre sí, porque ninguno de los dos dice cuál era la letra. Ø y Å
/// siguen la misma regla (OE u O; AA o A), y las letras que no llevan diacrítico separable se pliegan como en la zona
/// legible por máquina (ICAO 9303): Ł→L, Đ→D, Æ→AE, Œ→OE.</item>
/// <item>Partículas «von», «van», «de», «del», «de la», «de los» y «de las»: se quitan siempre, en los dos lados,
/// para que «Hans von Weizsäcker» case con «WEIZSAECKER HANS» y «María del Carmen» con «MARIA CARMEN». Otras
/// («der», «da», «dos», «zu») hoy cuentan como palabra.</item>
/// <item>Guiones, comas, puntos y espacios (también los múltiples) separan palabras; el apóstrofo se quita y une
/// («O'Brien» → «OBRIEN»).</item>
/// <item>Un nombre con dígitos, sin ninguna palabra útil o con iniciales (una palabra de una sola letra, «J.») no es
/// cotejable: con una inicial no se puede afirmar ni negar que sea la misma persona. Afecta también a la conjunción
/// «y» de apellidos compuestos («Ortega y Gasset»), que hoy da «no cotejable».</item>
/// </list>
/// </summary>
public static class NormalizadorNombrePersona
{
    public static NombrePersonaNormalizado Normalizar(string? texto)
    {
        if (string.IsNullOrWhiteSpace(texto) || texto.Any(char.IsDigit))
            return NombrePersonaNormalizado.NoCotejable;

        var palabras = Palabras(texto.ToUpperInvariant());
        var tokens = new List<PalabraNombre>();
        for (var i = 0; i < palabras.Count; i++)
        {
            var palabra = palabras[i];
            if (palabra == "DE" && i + 1 < palabras.Count && palabras[i + 1] is "LA" or "LOS" or "LAS")
            {
                i++;
                continue;
            }

            if (palabra is "VON" or "VAN" or "DE" or "DEL")
                continue;

            if (palabra.Length == 1)
                return NombrePersonaNormalizado.NoCotejable;

            tokens.Add(Transcribir(palabra));
        }

        return tokens.Count == 0 ? NombrePersonaNormalizado.NoCotejable : new NombrePersonaNormalizado(tokens);
    }

    private static List<string> Palabras(string texto)
    {
        var palabras = new List<string>();
        var actual = new StringBuilder();
        foreach (var caracter in texto)
        {
            if (caracter is '\'' or '’' or '´' or '`' or 'ʼ')
                continue;

            if (char.IsLetter(caracter))
            {
                actual.Append(caracter);
                continue;
            }

            if (char.GetUnicodeCategory(caracter) is UnicodeCategory.NonSpacingMark)
            {
                actual.Append(caracter);
                continue;
            }

            if (actual.Length > 0)
            {
                palabras.Add(actual.ToString());
                actual.Clear();
            }
        }

        if (actual.Length > 0)
            palabras.Add(actual.ToString());

        // Las palabras se comparan ya sin diacríticos (salvo la diéresis alemana, que Transcribir trata aparte), para
        // que las partículas y las iniciales se reconozcan igual con o sin tilde.
        return palabras.Select(QuitarDiacriticosSalvoDieresisAlemana).Where(p => p.Length > 0).ToList();
    }

    internal static PalabraNombre Transcribir(string palabra)
    {
        var transliterada = new StringBuilder(palabra.Length + 2);
        var sinDieresis = new StringBuilder(palabra.Length + 1);
        foreach (var caracter in palabra)
        {
            switch (caracter)
            {
                case 'Ä': transliterada.Append("AE"); sinDieresis.Append('A'); break;
                case 'Ö': transliterada.Append("OE"); sinDieresis.Append('O'); break;
                case 'Ü': transliterada.Append("UE"); sinDieresis.Append('U'); break;
                case 'Ø': transliterada.Append("OE"); sinDieresis.Append('O'); break;
                case 'Å': transliterada.Append("AA"); sinDieresis.Append('A'); break;
                default: transliterada.Append(caracter); sinDieresis.Append(caracter); break;
            }
        }

        return new PalabraNombre(transliterada.ToString(), sinDieresis.ToString());
    }

    internal static string QuitarDiacriticosSalvoDieresisAlemana(string palabra)
    {
        // ß (y su mayúscula ẞ) pasa a SS antes de descomponer; ToUpperInvariant deja la ß minúscula tal cual. Las
        // letras que FormD no descompone se pliegan como en la zona legible por máquina (ICAO 9303): Ł→L, Đ→D, Æ→AE,
        // Œ→OE; Ø queda para Transcribir, que la trata como Ö.
        var plegada = new StringBuilder(palabra)
            .Replace("ß", "SS").Replace("ẞ", "SS")
            .Replace('Ł', 'L').Replace('Đ', 'D')
            .Replace("Æ", "AE").Replace("Œ", "OE")
            .ToString();
        var resultado = new StringBuilder(plegada.Length);
        foreach (var caracter in plegada.Normalize(NormalizationForm.FormD))
        {
            if (char.GetUnicodeCategory(caracter) is UnicodeCategory.NonSpacingMark)
            {
                // U+0308 (diéresis combinante) tras A, O o U se recompone en Ä, Ö o Ü, y U+030A (anillo) tras A en Å;
                // tras cualquier otra letra (Ï, Ë, Ÿ, Ů) se quitan como cualquier tilde.
                if (caracter == '̈' && resultado.Length > 0 && resultado[^1] is 'A' or 'O' or 'U')
                    resultado[^1] = resultado[^1] switch { 'A' => 'Ä', 'O' => 'Ö', _ => 'Ü' };
                else if (caracter == '̊' && resultado.Length > 0 && resultado[^1] == 'A')
                    resultado[^1] = 'Å';
                continue;
            }

            resultado.Append(caracter);
        }

        return resultado.ToString();
    }
}

/// <summary>
/// Una palabra de un nombre normalizado, con sus dos formas: la transliterada (Ü→UE) y la que solo quita la diéresis
/// (Ü→U). Sin diéresis, las dos formas son la misma.
/// </summary>
public sealed record PalabraNombre(string Transliterada, string SinDieresis)
{
    public bool Casa(PalabraNombre otra) =>
        Transliterada == otra.Transliterada || SinDieresis == otra.SinDieresis;

    public override string ToString() => Transliterada;
}

/// <summary>
/// Resultado de <see cref="NormalizadorNombrePersona.Normalizar"/>: las palabras útiles del nombre, en el orden leído,
/// o «no cotejable» (vacío, con dígitos o con iniciales).
/// </summary>
public sealed class NombrePersonaNormalizado
{
    public static readonly NombrePersonaNormalizado NoCotejable = new([]);

    internal NombrePersonaNormalizado(IReadOnlyList<PalabraNombre> palabras) => Palabras = palabras;

    public IReadOnlyList<PalabraNombre> Palabras { get; }

    public bool EsCotejable => Palabras.Count > 0;

    public override string ToString() => string.Join(' ', Palabras);
}
