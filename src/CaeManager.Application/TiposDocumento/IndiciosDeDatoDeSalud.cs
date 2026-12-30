using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using CaeManager.Application.Common;
using CaeManager.Domain.Common;
using CaeManager.Domain.Documentos;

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
        "ANTIGEN", "AUDIOMETR", "ESPIROMETR", "CARDIOGRAMA", "OFTALMOLOG", "RADIOGRAF", "ECOGRAF", "VACUNA", "INMUNIZ", "COVID",
        // Situaciones de la persona.
        "DISCAPACI", "MINUSVAL", "INCAPACI", "INVALIDEZ", "EMBARAZ", "EMBARAS", "MATERNIDAD", "MATERNITAT", "LACTANCIA",
        "GESTANTE", "ALERGI", "ALLERGI",
    ];

    private static readonly HashSet<string> Palabras =
        ["MEDIC", "MEDICS", "APTO", "APTA", "APTOS", "APTAS", "APTE", "APTES", "PCR", "ECG", "VIH", "SIDA", "SANG", "PSICO"];

    /// <summary>
    /// «Baja», «IT» y «mutua» tienen usos corrientes (la baja tensión, el certificado de la mutua): solo son médicos si el
    /// documento los comunica o los justifica.
    /// </summary>
    private static readonly HashSet<string> Comunican =
    [
        "PARTE", "PARTES", "PART", "PARTS", "COMUNICADO", "COMUNICADOS", "INFORME", "INFORMES", "INVESTIGACION", "JUSTIFICANTE", "JUSTIFICANTES",
        "COMUNICAT", "COMUNICATS", "INVESTIGACIO", "JUSTIFICANT", "JUSTIFICANTS", "LABORAL", "LABORALES",
        "COMUNICACION", "COMUNICACIO", "NOTIFICACION", "NOTIFICACIO", "VOLANTE", "VOLANT",
    ];

    private static readonly HashSet<string> Comunicados =
        ["BAJA", "BAJAS", "BAIXA", "BAIXES", "IT", "MUTUA"];

    /// <summary>«PARTEDEBAJA»: sin mayúsculas que separen, se reconoce la frase entera en una sola palabra.</summary>
    private static readonly Regex ParteEnUnaPalabra = new(
        $@"\b({string.Join('|', Comunican)})(DE|D|POR|PER)(?:LA)?({string.Join('|', Comunicados)}|ALTAS?|CONFIRMACION)\b", RegexOptions.CultureInvariant);

    /// <summary>
    /// Con qué sensibilidad nace un tipo creado a mano: los de Trabajador, como dato personal corriente salvo que su nombre o sus
    /// alias sugieran información médica. Los de Empresa requieren además la declaración autorizada en el alta.
    /// </summary>
    public static SensibilidadDocumental SensibilidadAlCrear(AmbitoAplicacion ambito, IEnumerable<string?> nombres,
        bool declaracionOrdinaria = false) =>
        (ambito == AmbitoAplicacion.Trabajador || (ambito == AmbitoAplicacion.Empresa && declaracionOrdinaria)) && !Hay(nombres)
            ? SensibilidadDocumental.DatosPersonales : SensibilidadDocumental.CategoriaEspecialSalud;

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
            // «I.T.» es «IT» y «al·lèrgia» es «allèrgia»: el punto no separa las letras de una sigla ni las de la ela geminada.
            visible = SiglaConPuntos().Replace(
                ElaGeminada().Replace(visible.Normalize(NormalizationForm.FormKC), ""),
                sigla => string.Concat(sigla.Value.Where(char.IsLetter)));
            // Tal cual y con las palabras pegadas separadas por sus mayúsculas («ParteDeBaja»): basta con una de las dos.
            return Sugiere(TextoDeBusqueda.Normalizar(visible))
                || Sugiere(TextoDeBusqueda.Normalizar(Pegadas().Replace(visible, " ")));
        }
        catch (ArgumentException)
        {
            // No es Unicode válido: no se puede saber qué dice.
            return true;
        }
    }

    private static bool Sugiere(string normalizado)
    {
        var frase = ParteEnUnaPalabra.Replace(NoLetras().Replace(normalizado, " "), "$1 $2 $3");
        frase = OtrosUsos().Replace(NoAptoEnUnaPalabra().Replace(frase, " NO $1"), " ");
        var palabras = frase.Split(' ', StringSplitOptions.RemoveEmptyEntries);

        return palabras.Any(p => Palabras.Contains(p) || Raices.Any(r => p.Contains(r, StringComparison.Ordinal)))
            || (palabras.Any(Comunican.Contains) && palabras.Any(Comunicados.Contains))
            || (palabras.Contains("IT") && palabras.Any(p => p is "BAJA" or "BAJAS" or "BAIXA" or "BAIXES"))
            || ExpresionesMedicas().IsMatch(frase);
    }

    /// <summary>Donde una minúscula da paso a una mayúscula.</summary>
    [GeneratedRegex(@"(?<=\p{Ll})(?=\p{Lu})")]
    private static partial Regex Pegadas();

    /// <summary>
    /// Solo las siglas que usa esta lista, enteras: ni se comen la conjunción que las sigue («I.T. y alta») ni se reconocen
    /// dentro de otra más larga («I.T.C.»).
    /// </summary>
    [GeneratedRegex(@"(?<!\p{L})(?<!(?<!\p{L})\p{L}\.)(I\.\s?T\.\s?V|T\.\s?G\.\s?S\.\s?S|R\.\s?E\.\s?T\.\s?A|S\.\s?I\.\s?D\.\s?A"
        + @"|V\.\s?I\.\s?H|P\.\s?C\.\s?R|E\.\s?C\.\s?G|P\.\s?R\.\s?L|I\.\s?T|S\.\s?S)(?!\p{L})(?!\.(?![YyIi])\p{L}(?!\p{L}))", RegexOptions.IgnoreCase)]
    private static partial Regex SiglaConPuntos();

    [GeneratedRegex(@"(?<=[lL])[·•∙⋅‧.\-](?=[lL])")]
    private static partial Regex ElaGeminada();

    [GeneratedRegex(@"NO(APT[OAE]S?)\b")]
    private static partial Regex NoAptoEnUnaPalabra();

    [GeneratedRegex(@"[^\p{L}]+")]
    private static partial Regex NoLetras();

    /// <summary>El alta médica y la confirmación de la incapacidad: «alta» a secas es la de la Seguridad Social. Y la protección especial de una persona.</summary>
    [GeneratedRegex(@"\b((PARTES?|PARTS?) ((DE|D|POR|PER) )?(LA |L )?(ALTAS?|ALTES|CONFIRMACION?)|(COMUNICADOS?|COMUNICATS?) (DE|D) (LA |L )?(ALTAS?|ALTES|CONFIRMACION?)(?! ((EN|A|DE) )?(LA |EL )?(SEGURIDAD SOCIAL|SEGURETAT SOCIAL|TGSS|SS|RETA)\b)"
        + @"|(BAJAS?|BAIXA|BAIXES) (POR|PER) CONTINGENCI(AS?|ES) COMUN(ES|S|A)?|ESPECIALMENTE? SENSIBLES?)\b")]
    private static partial Regex ExpresionesMedicas();

    /// <summary>
    /// Expresiones corrientes de prevención, de transporte y de trámites que llevan una de esas palabras sin hablar de la salud
    /// de nadie. Se quita solo la expresión, con sus terminaciones exactas: lo demás del nombre, también si va pegado, se sigue
    /// mirando. Un parte de alta o de baja es médico aunque nombre a la Seguridad Social, salvo que la baja sea de otro
    /// documento que el nombre añade detrás («Parte de trabajo y justificante de baja en la Seguridad Social»).
    /// </summary>
    [GeneratedRegex(@"\b(SEGURIDAD (Y |E )?SALUD|SALUD Y SEGURIDAD|SEGURETAT I SALUT|SALUT I SEGURETAT|APTITUD PROFESIONAL|APTITUD PROFESSIONAL"
        + @"|BAJA TENSION|BAIXA TENSIO|FITOSANITARI(O|A|OS|AS|S|ES)?|HIGIENICO ?SANITARI(O|A|OS|AS|S|ES)?"
        + @"|(?<!\b(PARTES?|PARTS?|COMUNICADOS?|COMUNICATS?) ([YIO] \p{L}+ )?((?![YIO] (JUSTIFICANTES?|JUSTIFICANTS?|CERTIFICADOS?|CERTIFICATS?) )\p{L}+ )*)(ALTAS?|BAJAS?|ALTES|BAIXA|BAIXES)( [YIO] (ALTAS?|BAJAS?|ALTES|BAIXA|BAIXES))? ((EN|A|DE) )?(LA |EL )?(SEGURIDAD SOCIAL|SEGURETAT SOCIAL|TGSS|SS|RETA)"
        + @"|PROTOCOLS? D ACTUACIO EN CAS D ACCIDENTS?|PROTOCOLOS? DE ACTUACION EN CASO DE ACCIDENTES?"
        + @"|(?<=\b(PRL|PREVENCION|PREVENCIO|RIESGOS LABORALES|RISCOS LABORALS) )EN (CENTROS? SANITARIOS?|CENTRES? SANITARIS?)"
        + @"|(?<=\b(CURSO|CURS|FORMACION|FORMACIO) ((DE|EN) )?)SALU[DT] LABORAL"
        + @"|(?<=\b(MUTUA|SEGURO|POLIZA|ASSEGURANCA|POLISSA|PREVENCION|PREVENCIO) (COLECTIV[OA] |COL ?LECTIVA )?)(DE|D|CONTRA) ACCIDENT(E|ES|S)?)\b")]
    private static partial Regex OtrosUsos();
}
