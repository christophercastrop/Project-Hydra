using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using CaeManager.Domain.Trabajadores.CotejoTitular;

namespace CaeManager.Domain.Documentos;

/// <summary>
/// Una razón social preparada para compararla sin IA (<see cref="CotejoEmpleadorDocumento"/>): el nombre sin tildes,
/// mayúsculas, puntuación ni espacios, y aparte la familia de su forma jurídica, si la lleva al final.
///
/// <list type="bullet">
/// <item>Tildes y diéresis alemanas, como en <see cref="NormalizadorNombrePersona"/>: «Müller» casa con «MUELLER» y con
/// «MULLER». «&amp;» es «Y».</item>
/// <item>Los espacios no cuentan: «S. L.», «S.L.» y «SL» son lo mismo, y también «Monta Norte» y «Montanorte».</item>
/// <item>Forma jurídica por familias: «S.L.», «S.L.U.», «S.R.L.», «S.L.P.» y «Sociedad Limitada Unipersonal» son la misma;
/// «S.A.», otra. Si uno de los dos nombres no la dice, no cuenta. Si las dos la dicen y son distintas, no casan:
/// «Norte, S.L.» no es «Norte, S.A.». Una forma que no está en la lista se queda en el nombre.</item>
/// <item>Las cooperativas son una sola familia, lleven o no el apellido autonómico («S. Coop. And.», «S. Coop. Mad.»).</item>
/// <item>«Sal» escrito como una palabra es parte del nombre («Minas de Sal»); «S.A.L.», con puntos o espacios, es la forma
/// jurídica.</item>
/// <item>El nombre tiene que ser el mismo entero: «Grupo Norte» no es «Grupo Norte Servicios».</item>
/// </list>
/// </summary>
internal sealed partial class RazonSocialNormalizada
{
    private readonly PalabraNombre _nombre;
    private readonly string? _formaJuridica;

    private RazonSocialNormalizada(PalabraNombre nombre, string? formaJuridica)
    {
        _nombre = nombre;
        _formaJuridica = formaJuridica;
    }

    /// <summary><c>null</c> si el texto no tiene ninguna letra ni cifra.</summary>
    public static RazonSocialNormalizada? Crear(string? texto)
    {
        var palabras = Palabras(texto ?? string.Empty);
        if (palabras.Count == 0)
            return null;

        // La forma más larga que cierre el nombre, dejando siempre al menos una palabra: «X, Sociedad Limitada» entera, no
        // solo «Limitada».
        for (var desde = 1; desde < palabras.Count; desde++)
        {
            if (desde == palabras.Count - 1 && palabras[desde] == "SAL")
                break;

            if (FormaJuridica(string.Concat(palabras.Skip(desde))) is { } forma)
                return new(NormalizadorNombrePersona.Transcribir(string.Concat(palabras.Take(desde))), forma);
        }

        return new(NormalizadorNombrePersona.Transcribir(string.Concat(palabras)), null);
    }

    public bool Casa(RazonSocialNormalizada otra) =>
        _nombre.Casa(otra._nombre)
        && (_formaJuridica is null || otra._formaJuridica is null || _formaJuridica == otra._formaJuridica);

    private static List<string> Palabras(string texto)
    {
        var limpio = new StringBuilder();
        foreach (var caracter in texto.ToUpperInvariant().Replace("&", " Y ", StringComparison.Ordinal))
        {
            if (caracter is '\'' or '’' or '´' or '`' or 'ʼ')
                continue;

            limpio.Append(char.IsLetterOrDigit(caracter) || char.GetUnicodeCategory(caracter) is UnicodeCategory.NonSpacingMark
                ? caracter
                : ' ');
        }

        return NormalizadorNombrePersona.QuitarDiacriticosSalvoDieresisAlemana(limpio.ToString())
            .Split(' ', StringSplitOptions.RemoveEmptyEntries).ToList();
    }

    private static string? FormaJuridica(string final) =>
        RegexLimitada().IsMatch(final) ? "SL"
        : RegexAnonima().IsMatch(final) ? "SA"
        : RegexCooperativa().IsMatch(final) ? "COOP"
        : final switch
        {
            "CB" or "COMUNIDADDEBIENES" => "CB",
            "SC" or "SCP" or "SOCIEDADCIVIL" or "SOCIEDADCIVILPARTICULAR" or "SOCIEDADCIVILPRIVADA" or "SOCIEDADCIVILPROFESIONAL" => "SC",
            "LDA" or "LTDA" or "UNIPESSOALLDA" => "LDA",
            "GMBH" => "GMBH",
            "SARL" => "SARL",
            _ => null,
        };

    [GeneratedRegex("^(SL|SRL|(SOCIEDAD|SDAD)(DERESPONSABILIDAD)?LIMITADA)(L|LABORAL|P|PROFESIONAL|NE|NUEVAEMPRESA)?(U|(SOCIEDAD)?UNIPERSONAL)?$")]
    private static partial Regex RegexLimitada();

    [GeneratedRegex("^(SA|(SOCIEDAD|SDAD)ANONIMA)(L|LABORAL)?(U|(SOCIEDAD)?UNIPERSONAL)?$")]
    private static partial Regex RegexAnonima();

    [GeneratedRegex("^((S|SDAD|SOCIEDAD)?COOP(ERATIVA)?(LIMITADA|LTDA|L)?"
        + "(AND(ALUZA)?|ARAG(ONESA)?|ASTUR(IANA)?|BALEAR|CANARIA|CANTABRA|CAT(ALANA)?|CL|CLM|EXT(REMENA)?|GAL(EGA|LEGA)?"
        + "|MAD(RILENA)?|MUR(CIANA)?|NAV(ARRA)?|RIOJANA|VASCA|V(ALENCIANA)?)?(LIMITADA|LTDA|L)?|SCL|SCCL)$")]
    private static partial Regex RegexCooperativa();
}