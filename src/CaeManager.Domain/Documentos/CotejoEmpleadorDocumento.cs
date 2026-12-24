using System.Text.RegularExpressions;
using CaeManager.Domain.Common;

namespace CaeManager.Domain.Documentos;

/// <summary>Resultado de cotejar el empleador leído en un Documento de Trabajador con la Empresa del Trabajador.</summary>
public enum ResultadoCotejoEmpleador
{
    Coincide,
    NoCoincide,

    /// <summary>No se leyó ningún empleador, o lo leído no permite afirmar nada: ni que coincide ni que no.</summary>
    SinCotejar,
}

/// <summary>
/// Alerta de empleador de la Revisión IA: el empleador que leyó la IA frente a la Empresa del Trabajador, sin IA. Es una
/// alerta y no un rechazo: decide el Gestor CAE.
///
/// <b>Regla.</b> Manda el identificador fiscal, si el leído es español y su dígito de control cuadra: igual al de la
/// Empresa, coincide; el NIF de otra Empresa, no coincide, se llame como se llame. Si no hay identificador que comparar
/// (no se leyó, está mal leído, es extranjero o la Empresa no tiene), decide la razón social
/// (<see cref="RazonSocialNormalizada"/>). Sin nada que comparar, <see cref="ResultadoCotejoEmpleador.SinCotejar"/>:
/// muchos documentos no dicen el empleador, así que callar no es una alerta, y tampoco se da por cotejado.
///
/// <b>Un DNI o un NIE nunca da «no coincide».</b> Puede ser el de la propia persona trabajadora y no el de su empleador;
/// lo mismo el número personal de un A1, que no es un identificador fiscal español. Solo sirve para coincidir, cuando la
/// Empresa del Trabajador es un autónomo con ese DNI o NIE. En ese caso su razón social es un nombre de persona y también
/// se admite en la forma «APELLIDOS, NOMBRE» (<see cref="CotejoTitularDocumento"/>).
///
/// <b>Dos casos aceptados.</b> Si la Empresa es un autónomo y el documento da su mismo nombre con otro DNI, coincide: es la
/// consecuencia de que un DNI ajeno nunca decida. Si un Trabajador autónomo figura como su propio empleador y su Empresa en
/// la ficha es otra, no coincide: la comparación es siempre con la Empresa de la ficha.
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
    /// El identificador del texto leído, sin su rótulo («CIF: …», «N.I.F. …»). <c>null</c> si no es exactamente uno: con dos
    /// distintos, o con cualquier otra cosa que no se entienda, el identificador no decide.
    /// </summary>
    private static ClaveIdentificador? Clave(string? texto)
    {
        var claves = RegexRotulo().Replace((texto ?? string.Empty).ToUpperInvariant(), "|")
            .Split(['|', ':', '/', ',', ';', '(', ')', '\n'])
            .Where(parte => parte.Any(char.IsLetterOrDigit))
            .Select(ClaveSinRotulo)
            .Distinct()
            .ToList();
        return claves is [var unica] ? unica : null;
    }

    // Un rótulo puede ir pegado al identificador («NIFB…»), pero no ser el principio de otra palabra.
    [GeneratedRegex(@"(?<![\p{L}\d])(?:C[\s.]*I[\s.]*F|N[\s.]*I[\s.]*[FE]|D[\s.]*N[\s.]*I|IVA|VAT|N[\s.]*[º°]|(?:C[OÓ]DIGO|N[UÚ]MERO)\s+DE\s+IDENTIFICACI[OÓ]N\s+FISCAL)(?!\p{L}{2})[\s.]*")]
    private static partial Regex RegexRotulo();

    /// <summary>El número de IVA intracomunitario español es el NIF con «ES» delante.</summary>
    private static ClaveIdentificador? ClaveSinRotulo(string identificador)
    {
        var limpio = ValidadorIdentificacion.Normalizar(identificador);
        return ClaveIdentificador.DesdeDocumentoEspanol(
            limpio is { Length: 11 } && limpio.StartsWith("ES", StringComparison.Ordinal) ? limpio[2..] : limpio);
    }
}