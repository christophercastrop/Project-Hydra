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
/// Tenants; uno protegido de menos enseña un dato de salud. Es una salvaguarda, no una garantía: un nombre que no diga
/// nada médico («Documento 3») nace legible, porque se decidió no preguntarlo. Si falta una palabra, se añade a la lista.
/// Los nombres corrientes del catálogo inicial no pueden dar indicio (<c>SensibilidadDocumentalUnPuntoDeConsultaTests</c>).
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
        // Accidentes y lesiones: el documento puede describir el daño. El seguro, la mutua y la prevención se exceptúan abajo.
        "ACCIDENT", "LESIO",
        // Pruebas.
        "ANALITIC", "ANALITIQUE", "SANGRE", "SANGUINE", "ORINA", "SEROLOG", "TOXICOLOG", "ALCOHOL", "DROGA", "DROGUE",
        "AUDIOMETR", "ESPIROMETR", "CARDIOGRAMA", "OFTALMOLOG", "RADIOGRAF", "ECOGRAF", "VACUNA", "INMUNIZ", "COVID",
        // Situaciones de la persona.
        "DISCAPACI", "MINUSVAL", "INCAPACI", "INVALIDEZ", "EMBARAZ", "EMBARAS", "MATERNIDAD", "MATERNITAT", "LACTANCIA",
        "GESTANTE", "ALERGI", "ALLERGI",
    ];

    private static readonly HashSet<string> Palabras =
        ["MEDIC", "MEDICS", "APTO", "APTA", "APTOS", "APTAS", "APTE", "APTES", "PCR", "VIH", "SIDA", "SANG", "PSICO"];

    /// <summary>
    /// «Baja», «IT» y «mutua» tienen usos corrientes (la baja tensión, el certificado de la mutua): solo son médicos si el
    /// documento los comunica o los justifica.
    /// </summary>
    private static readonly HashSet<string> Comunican =
    [
        "PARTE", "PARTES", "COMUNICADO", "COMUNICADOS", "INFORME", "INFORMES", "INVESTIGACION", "JUSTIFICANTE", "JUSTIFICANTES",
        "COMUNICAT", "COMUNICATS", "INVESTIGACIO", "JUSTIFICANT", "JUSTIFICANTS", "LABORAL", "LABORALES",
        "COMUNICACION", "COMUNICACIO", "NOTIFICACION", "NOTIFICACIO", "VOLANTE", "VOLANT",
    ];

    private static readonly HashSet<string> Comunicados =
        ["BAJA", "BAJAS", "BAIXA", "BAIXES", "IT", "MUTUA"];

    /// <summary>¿Alguno de los textos sugiere información médica? Los nulos y los vacíos no sugieren nada.</summary>
    public static bool Hay(IEnumerable<string?> textos) => textos.Any(Hay);

    /// <inheritdoc cref="Hay(IEnumerable{string?})"/>
    public static bool Hay(string? texto)
    {
        if (string.IsNullOrWhiteSpace(texto))
            return false;

        // Los caracteres invisibles (guion opcional, espacio de ancho cero) no separan: partirían la palabra que esconden.
        var visible = string.Concat(texto.Where(c => CharUnicodeInfo.GetUnicodeCategory(c) != UnicodeCategory.Format));
        try
        {
            // Tal cual y con las palabras pegadas separadas por sus mayúsculas («ParteDeBaja»): basta con una de las dos.
            return Sugiere(TextoDeBusqueda.Normalizar(visible))
                || Sugiere(TextoDeBusqueda.Normalizar(Pegadas().Replace(visible.Normalize(), " ")));
        }
        catch (ArgumentException)
        {
            // No es Unicode válido: no se puede saber qué dice.
            return true;
        }
    }

    private static bool Sugiere(string normalizado)
    {
        var frase = OtrosUsos().Replace(NoLetras().Replace(normalizado, " "), " ");
        var palabras = frase.Split(' ', StringSplitOptions.RemoveEmptyEntries);

        return palabras.Any(p => Palabras.Contains(p) || Raices.Any(r => p.Contains(r, StringComparison.Ordinal)))
            || (palabras.Any(Comunican.Contains) && palabras.Any(Comunicados.Contains))
            || ExpresionesMedicas().IsMatch(frase);
    }

    /// <summary>Donde una minúscula da paso a una mayúscula.</summary>
    [GeneratedRegex(@"(?<=\p{Ll})(?=\p{Lu})")]
    private static partial Regex Pegadas();

    [GeneratedRegex(@"[^\p{L}]+")]
    private static partial Regex NoLetras();

    /// <summary>El alta médica y la confirmación de la incapacidad: «alta» a secas es la de la Seguridad Social. Y la protección especial de una persona.</summary>
    [GeneratedRegex(@"\b(PARTES? (DE )?(ALTAS?|CONFIRMACION)|COMUNICATS? (D |DE )(ALTA|CONFIRMACIO)|ESPECIALMENTE? SENSIBLES?)\b")]
    private static partial Regex ExpresionesMedicas();

    /// <summary>
    /// Expresiones corrientes de prevención, de transporte y de trámites que llevan una de esas palabras sin hablar de la salud
    /// de nadie. Se quita solo la expresión, con sus terminaciones exactas: lo demás del nombre, también si va pegado, se sigue mirando. Un parte de alta o de baja es médico aunque
    /// nombre a la Seguridad Social.
    /// </summary>
    [GeneratedRegex(@"\b(SEGURIDAD (Y |E )?SALUD|SALUD Y SEGURIDAD|SEGURETAT I SALUT|SALUT I SEGURETAT|APTITUD PROFESIONAL|APTITUD PROFESSIONAL"
        + @"|BAJA TENSION|BAIXA TENSIO|FITOSANITARI(O|A|OS|AS|S|ES)?|HIGIENICO ?SANITARI(O|A|OS|AS|S|ES)?"
        + @"|(?<!\b(PARTES?|COMUNICADOS?|COMUNICATS?) ((DE|D) )?)(ALTAS?|BAJAS?|ALTES|BAIXA|BAIXES)( [YIO] (ALTAS?|BAJAS?|ALTES|BAIXA|BAIXES))? ((EN|A|DE) )?(LA |EL )?(SEGURIDAD SOCIAL|SEGURETAT SOCIAL|TGSS|RETA)"
        + @"|(?<=\b(CURSO|CURS|FORMACION|FORMACIO) ((DE|EN) )?)SALU[DT] LABORAL"
        + @"|(?<=\b(MUTUA|SEGURO|POLIZA|ASSEGURANCA|POLISSA|PREVENCION|PREVENCIO) (COLECTIV[OA] |COL LECTIVA )?)(DE|D|CONTRA) ACCIDENT(E|ES|S)?)\b")]
    private static partial Regex OtrosUsos();
}
