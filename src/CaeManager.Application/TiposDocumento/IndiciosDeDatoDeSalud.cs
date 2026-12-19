using System.Globalization;
using System.Text.RegularExpressions;
using CaeManager.Application.Common;

namespace CaeManager.Application.TiposDocumento;

/// <summary>
/// ¿Sugiere un nombre o un alias escrito a mano que el tipo de documento lleva información médica? Es la salvaguarda del alta y
/// de la edición de tipos (Chris, 2026-12-19: «no preguntarlo»), y la <b>única lista</b> de esos indicios. Solo sirve para
/// proteger: quién puede leer un documento lo sigue decidiendo <c>TipoDocumento.Sensibilidad</c>, nunca el nombre.
///
/// <para>
/// Compara sin mayúsculas ni tildes (<see cref="TextoDeBusqueda.Normalizar"/>) y trata como separador todo lo que no sea una
/// letra. Las raíces se buscan en cualquier punto de la palabra, así que cubren plurales, femeninos y palabras pegadas; las
/// palabras cortas o con otros significados, solo enteras. Ante la duda, protege: un tipo protegido de más no se lee entre
/// Tenants; uno protegido de menos enseña un dato de salud. No es exhaustiva: un nombre que no diga nada
/// («Documento 3») no se detecta.
/// </para>
/// </summary>
public static partial class IndiciosDeDatoDeSalud
{
    private static readonly string[] Raices =
    [
        // Medicina y vigilancia de la salud. «Medición» no es médica, y por eso no basta «MEDIC».
        "MEDICO", "MEDICA", "MEDICIN", "MEDIQUES", "METGE", "SALUD", "SALUT", "SANITARI", "CLINIC", "CLINIQUE", "HOSPITAL",
        "ENFERM", "MALALT", "PATOLOG", "DIAGNOS", "SINTOMA", "QUIRURG", "CIRUGIA", "FISIOTERAP", "RECONOCIMIENTO", "RECONEIXEMENT",
        "APTITUD", "PSICOLOG", "PSIQUIATR", "PSICOTECNIC", "PSICOFISIC",
        // Pruebas.
        "ANALITIC", "ANALITIQUE", "SANGRE", "SANGUINE", "ORINA", "SEROLOG", "TOXICOLOG", "ALCOHOL", "DROGA", "DROGUE",
        "AUDIOMETR", "ESPIROMETR", "CARDIOGRAMA", "OFTALMOLOG", "RADIOGRAF", "ECOGRAF", "VACUNA", "INMUNIZ", "COVID",
        // Situaciones de la persona.
        "DISCAPACI", "MINUSVAL", "INCAPACI", "INVALIDEZ", "EMBARAZ", "EMBARAS", "MATERNIDAD", "MATERNITAT", "LACTANCIA",
        "GESTANTE", "ALERGI", "ALLERGI",
    ];

    private static readonly HashSet<string> Palabras =
        ["MEDIC", "MEDICS", "APTO", "APTA", "APTOS", "APTAS", "APTE", "APTES", "PCR", "VIH", "SIDA"];

    /// <summary>Un accidente o una baja solo son médicos si el documento los comunica o los investiga: un seguro de accidentes o un curso de baja tensión, no.</summary>
    private static readonly HashSet<string> Comunican =
    [
        "PARTE", "PARTES", "COMUNICADO", "COMUNICADOS", "INFORME", "INFORMES", "INVESTIGACION", "JUSTIFICANTE", "JUSTIFICANTES",
        "COMUNICAT", "COMUNICATS", "INVESTIGACIO", "JUSTIFICANT", "JUSTIFICANTS", "LABORAL", "LABORALES",
    ];

    private static readonly HashSet<string> Comunicados =
        ["ACCIDENTE", "ACCIDENTES", "ACCIDENT", "ACCIDENTS", "BAJA", "BAJAS", "BAIXA", "BAIXES", "IT", "LESION", "LESIONES"];

    /// <summary>¿Alguno de los textos sugiere información médica? Los nulos y los vacíos no sugieren nada.</summary>
    public static bool Hay(IEnumerable<string?> textos) => textos.Any(Hay);

    /// <inheritdoc cref="Hay(IEnumerable{string?})"/>
    public static bool Hay(string? texto)
    {
        if (string.IsNullOrWhiteSpace(texto))
            return false;

        string normalizado;
        try
        {
            // Los caracteres invisibles (guion opcional, espacio de ancho cero) no separan: partirían la palabra que esconden.
            normalizado = TextoDeBusqueda.Normalizar(string.Concat(
                texto.Where(c => CharUnicodeInfo.GetUnicodeCategory(c) != UnicodeCategory.Format)));
        }
        catch (ArgumentException)
        {
            // No es Unicode válido: no se puede saber qué dice.
            return true;
        }

        var frase = OtrosUsos().Replace(NoLetras().Replace(normalizado, " "), " ");
        var palabras = frase.Split(' ', StringSplitOptions.RemoveEmptyEntries);

        return palabras.Any(p => Palabras.Contains(p) || Raices.Any(r => p.Contains(r, StringComparison.Ordinal)))
            || (palabras.Any(Comunican.Contains) && palabras.Any(Comunicados.Contains));
    }

    [GeneratedRegex(@"[^\p{L}]+")]
    private static partial Regex NoLetras();

    /// <summary>Expresiones corrientes de prevención y de transporte que llevan una de esas palabras sin hablar de la salud de nadie.</summary>
    [GeneratedRegex(@"\b(SEGURIDAD (Y |E )?SALUD|SALUD Y SEGURIDAD|SEGURETAT I SALUT|SALUT I SEGURETAT|APTITUD PROFESIONAL|APTITUD PROFESSIONAL|BAJA TENSION|BAIXA TENSIO)\b")]
    private static partial Regex OtrosUsos();
}
