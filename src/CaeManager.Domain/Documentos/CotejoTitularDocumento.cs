using System.Globalization;
using System.Text;

namespace CaeManager.Domain.Documentos;

/// <summary>Resultado de cotejar el nombre leído en un Documento de Trabajador con el Trabajador al que se subió.</summary>
public enum ResultadoCotejoTitular
{
    Coincide,
    NoCoincide,
    SinNombreLeido,
}

/// <summary>
/// Cotejo determinista, sin IA, del titular de un Documento de Trabajador: el nombre que leyó la IA frente al nombre
/// oficial (Nombre y Apellidos) y el alias del Trabajador (decisión de Chris, 2026-12-06: alerta de titular). Es una
/// alerta, no una verificación de identidad: que coincida no prueba que el documento sea de esa persona (la identidad la
/// fija el DNI); que no coincida, o que no se lea ningún nombre, saca la lectura de «Confirmar todos».
///
/// <b>Normalización</b> (casos del piloto, 2026-12-06): se compara por palabras, no por la cadena, y sin importar el
/// orden, las mayúsculas, las tildes, los guiones ni la coma de «APELLIDOS, NOMBRE». Las diéresis alemanas valen igual
/// escritas como diéresis, transliteradas (ä→ae, ö→oe, ü→ue, ß→ss) o sin ellas («MUELLER SCHMIDT, JUERGEN» y
/// «Muller Schmidt Jurgen» son Jürgen Müller-Schmidt). Las partículas «de», «del» y «von» no cuentan. Fuera de eso,
/// coinciden solo si tienen exactamente las mismas palabras: un nombre leído con una palabra de más o de menos que el
/// oficial no coincide con él (para eso está el alias). En la duda, alerta: el coste de un falso positivo es que la
/// lectura se acepte de una en una.
/// </summary>
public static class CotejoTitularDocumento
{
    private static readonly HashSet<string> Particulas = new(StringComparer.Ordinal) { "DE", "DEL", "VON" };

    public static ResultadoCotejoTitular Cotejar(string? nombreLeido, string nombreOficial, string? alias)
    {
        var leido = Formas(nombreLeido);
        if (leido.Transliterada.Length == 0)
            return ResultadoCotejoTitular.SinNombreLeido;

        return Coinciden(leido, Formas(nombreOficial)) || (alias is not null && Coinciden(leido, Formas(alias)))
            ? ResultadoCotejoTitular.Coincide
            : ResultadoCotejoTitular.NoCoincide;
    }

    private static bool Coinciden(FormasNombre a, FormasNombre b) =>
        b.Transliterada.Length > 0
        && (a.Transliterada.SequenceEqual(b.Transliterada, StringComparer.Ordinal)
            || a.SinDiacriticos.SequenceEqual(b.SinDiacriticos, StringComparer.Ordinal));

    private sealed record FormasNombre(string[] Transliterada, string[] SinDiacriticos);

    private static FormasNombre Formas(string? nombre)
    {
        if (string.IsNullOrWhiteSpace(nombre))
            return new FormasNombre([], []);

        var mayusculas = nombre.Normalize(NormalizationForm.FormC).ToUpperInvariant().Replace("ß", "SS").Replace("ẞ", "SS");
        var transliterada = mayusculas.Replace("Ä", "AE").Replace("Ö", "OE").Replace("Ü", "UE");
        return new FormasNombre(Palabras(transliterada), Palabras(mayusculas));
    }

    private static string[] Palabras(string texto)
    {
        var sinDiacriticos = new StringBuilder(texto.Length);
        foreach (var caracter in texto.Normalize(NormalizationForm.FormD))
        {
            if (CharUnicodeInfo.GetUnicodeCategory(caracter) != UnicodeCategory.NonSpacingMark)
                sinDiacriticos.Append(char.IsLetterOrDigit(caracter) ? caracter : ' ');
        }

        return sinDiacriticos.ToString()
            .Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Where(palabra => !Particulas.Contains(palabra))
            .Order(StringComparer.Ordinal)
            .ToArray();
    }
}
