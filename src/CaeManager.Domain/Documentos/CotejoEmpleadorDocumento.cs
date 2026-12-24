using System.Text.RegularExpressions;
using CaeManager.Domain.Common;

namespace CaeManager.Domain.Documentos;

/// <summary>Resultado de cotejar el empleador leído en un Documento de Trabajador con la Empresa del Trabajador.</summary>
public enum ResultadoCotejoEmpleador
{
    Coincide,
    NoCoincide,

    /// <summary>No hay un empleador leído que comparar: no se afirma ni que coincide ni que no.</summary>
    SinCotejar,
}

/// <summary>
/// Alerta de empleador de la Revisión IA: el empleador que leyó la IA frente a la Empresa del Trabajador, sin IA. Es una
/// alerta y no un rechazo: decide el Gestor CAE.
///
/// <b>Regla.</b> Manda el identificador fiscal español con el control correcto, lleve lo que lleve alrededor («CIF empresa: …»):
/// igual al de la Empresa, coincide; el NIF de otra Empresa, no coincide, se llame como se llame. El control en letra o en
/// cifra es el mismo NIF. Cuando el identificador no decide, decide la razón social (<see cref="RazonSocialNormalizada"/>).
/// Sin empleador leído, <see cref="ResultadoCotejoEmpleador.SinCotejar"/>: muchos documentos no lo dicen, así que no es una
/// alerta, y tampoco se da por cotejado.
///
/// <b>DNI, NIE y número personal de un A1.</b> Pueden ser los de la propia persona trabajadora y no los de su empleador, así
/// que no señalan a otra Empresa. Si la Empresa del Trabajador es un autónomo, su DNI o NIE coincide, y su nombre se admite
/// también en la forma «APELLIDOS, NOMBRE» (<see cref="CotejoTitularDocumento"/>).
/// </summary>
public static partial class CotejoEmpleadorDocumento
{
    /// <param name="razonSocial">La de la Empresa del Trabajador; vacía si no la hay, y entonces ningún empleador leído coincide.</param>
    public static ResultadoCotejoEmpleador Cotejar(
        string? nombreLeido, string? identificadorLeido, string razonSocial, string? identificadorEmpresa)
    {
        var leido = Clave(identificadorLeido);
        var esperado = Clave(identificadorEmpresa);
        if (leido is not null && leido == esperado)
            return ResultadoCotejoEmpleador.Coincide;

        var esDeOtraEmpresa = leido?.Tipo == TipoClaveIdentificador.NifEmpresa;
        if (esDeOtraEmpresa && (esperado is not null || string.IsNullOrWhiteSpace(razonSocial)))
            return ResultadoCotejoEmpleador.NoCoincide;

        if (RazonSocialNormalizada.Crear(nombreLeido) is not { } nombre)
            return ResultadoCotejoEmpleador.SinCotejar;

        var esAutonomo = esperado?.Tipo is TipoClaveIdentificador.Dni or TipoClaveIdentificador.Nie;
        return (RazonSocialNormalizada.Crear(razonSocial) is { } empresa && nombre.Casa(empresa))
            || (esAutonomo && CotejoTitularDocumento.Cotejar(nombreLeido, razonSocial, null) == ResultadoCotejoNombreTitular.Coincide)
            ? ResultadoCotejoEmpleador.Coincide
            : ResultadoCotejoEmpleador.NoCoincide;
    }

    /// <summary>
    /// El identificador fiscal español que hay en el texto: el texto entero, si lo es, o el único fragmento que lo sea. El
    /// texto de alrededor no cuenta.
    /// </summary>
    private static Identificador? Clave(string? texto)
    {
        var limpio = RegexGuionLargo().Replace((texto ?? string.Empty).ToUpperInvariant(), "-");
        if (Validar(limpio) is { } entero)
            return entero;

        var claves = RegexFragmento().Matches(limpio).Select(m => Validar(m.Groups[1].Value)).OfType<Identificador>().Distinct().ToList();
        return claves is [var unica] ? unica : null;
    }

    /// <summary>El número de IVA intracomunitario español es el NIF con «ES» delante.</summary>
    private static Identificador? Validar(string texto)
    {
        var limpio = ValidadorIdentificacion.Normalizar(texto);
        var clave = ClaveIdentificador.DesdeDocumentoEspanol(
            limpio is { Length: 11 } && limpio.StartsWith("ES", StringComparison.Ordinal) ? limpio[2..] : limpio);

        // El control de un NIF de Empresa se deduce de lo demás y en algunos se escribe en letra o en cifra: ya validado, no
        // distingue a dos Empresas.
        return clave is null ? null
            : new(clave.Tipo, clave.Tipo == TipoClaveIdentificador.NifEmpresa ? clave.Valor[..^1] : clave.Valor);
    }

    private readonly record struct Identificador(TipoClaveIdentificador Tipo, string Numero);

    [GeneratedRegex(@"[\u2010-\u2015\u2212]")]
    private static partial Regex RegexGuionLargo();

    // Un fragmento con forma de DNI, NIE o NIF (letra o cifra, siete cifras y control; «ES» y separadores opcionales).
    // - No puede tener una letra ni una cifra pegada: sería parte de un número más largo. Sí un rótulo («NIFB…») o «Nº».
    // - No empieza en la última inicial de unas siglas: en «N.I.F. 12345674-A» o «C.C.C. 12345674» no hay un NIF con F o C.
    // - No es el número de IVA austriaco («AT U…»).
    // - Va en una condición sin consumir para ver también los fragmentos que se solapan.
    [GeneratedRegex(
        @"(?:(?<![\p{L}\d-[ºª]])(?<!(?<!\p{L})\p{L}\.)(?<!(?<!\p{L})AT[\s.-]+)|(?<=(?:[CN]\.?I\.?[FE]|D\.?N\.?I)\.?))"
        + @"(?=((?:ES[\s.-]*)?[A-Z0-9][\s.-]*(?:[0-9][\s.-]*){7}[A-Z0-9])(?![\p{L}\d]))")]
    private static partial Regex RegexFragmento();
}