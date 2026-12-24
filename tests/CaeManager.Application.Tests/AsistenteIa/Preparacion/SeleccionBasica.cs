using System.Text.RegularExpressions;
using CaeManager.Application.AsistenteIa.Preparacion;

namespace CaeManager.Application.Tests.AsistenteIa.Preparacion;

/// <summary>
/// Referencia de la selección básica: sus expresiones y su orden de desempate, copiados a
/// propósito para que un cambio en <see cref="EnmascaradorIdentificadores"/> no la mueva.
/// </summary>
internal static class SeleccionBasica
{
    private static readonly (TipoIdentificadorEnmascarado Tipo, Regex Expresion)[] Formas =
    [
        (TipoIdentificadorEnmascarado.Correo, new Regex(@"[A-Za-z0-9._%+\-]+@[A-Za-z0-9\-]+(?:\.[A-Za-z0-9\-]+)*\.[A-Za-z]{2,}", RegexOptions.Compiled)),
        (TipoIdentificadorEnmascarado.DocumentoPersona, new Regex(@"(?<![\p{L}\p{N}])[XYZ][\s\-]?\d{7}[\s\-]?[A-Z](?![\p{L}\p{N}])", RegexOptions.IgnoreCase | RegexOptions.Compiled)),
        (TipoIdentificadorEnmascarado.DocumentoPersona, new Regex(@"(?<![\p{L}\p{N}.])(?:\d{7,8}|\d{1,2}\.\d{3}\.\d{3})[\s\-]?[A-Z](?![\p{L}\p{N}])", RegexOptions.IgnoreCase | RegexOptions.Compiled)),
        (TipoIdentificadorEnmascarado.DocumentoPersona, new Regex(@"\b(?:DNI|NIF|NIE|documento)\b\s*(?:n[º°o.]*\s*)?:?\s*(?<valor>\d{7,8}|\d{1,2}\.\d{3}\.\d{3})(?![\p{L}\p{N}])", RegexOptions.IgnoreCase | RegexOptions.Compiled)),
        (TipoIdentificadorEnmascarado.NifEmpresa, new Regex(@"(?<![\p{L}\p{N}])[ABCDEFGHJNPQRSUVW][\s\-]?\d{7}[\s\-]?[0-9A-J](?![\p{L}\p{N}])", RegexOptions.IgnoreCase | RegexOptions.Compiled)),
        (TipoIdentificadorEnmascarado.Pasaporte, new Regex(@"(?<![\p{L}\p{N}])[A-Z]{3}\d{6}(?![\p{L}\p{N}])", RegexOptions.Compiled)),
        (TipoIdentificadorEnmascarado.Pasaporte, new Regex(@"\bpasaporte\b\s*(?:n[º°o.]*\s*)?:?\s*(?<valor>(?=[A-Z0-9]{0,11}\d)[A-Z0-9]{5,12})(?![\p{L}\p{N}])", RegexOptions.IgnoreCase | RegexOptions.Compiled)),
        (TipoIdentificadorEnmascarado.Telefono, new Regex(@"(?:(?<![\p{L}\p{N}@])(?:(?:\+|00)[1-9](?:[ .\-()]{0,3}\d){6,14}|[6-9]\d{8}|[6-9]\d{2}(?<s1>[ .\-])\d{3}\k<s1>\d{3}|[6-9]\d{2}(?<s2>[ .\-])\d{2}\k<s2>\d{2}\k<s2>\d{2}|[6-9]\d(?<s3>[ .\-])\d{3}\k<s3>\d{2}\k<s3>\d{2})|(?<![\p{N}@])(?:\([6-9]\d\)[ .\-]?(?:\d{7}|\d{3}(?<p1>[ .\-])\d{2}\k<p1>\d{2})|\([6-9]\d{2}\)[ .\-]?(?:\d{6}|\d{3}(?<p2>[ .\-])\d{3}|\d{2}(?<p3>[ .\-])\d{2}\k<p3>\d{2})))(?![\p{L}\p{N}@])", RegexOptions.Compiled)),
    ];

    private static readonly Regex Separadores = new(@"[\s\-.()]", RegexOptions.Compiled);

    public static List<(int Inicio, int Fin, TipoIdentificadorEnmascarado Tipo, string Valor)> Buscar(string texto)
    {
        var candidatos = Formas
            .SelectMany((f, orden) => f.Expresion.Matches(texto).Select(m =>
            {
                var g = m.Groups["valor"].Success ? m.Groups["valor"] : m.Groups[0];
                return (g.Index, g.Length, f.Tipo, orden, g.Value);
            }))
            .OrderBy(c => c.Index).ThenByDescending(c => c.Length).ThenBy(c => c.orden);

        var elegidos = new List<(int Inicio, int Fin, TipoIdentificadorEnmascarado Tipo, string Valor)>();
        var fin = 0;
        foreach (var c in candidatos)
        {
            if (c.Index < fin)
                continue;

            fin = c.Index + c.Length;
            elegidos.Add((c.Index, fin, c.Tipo, Normalizar(c.Value, c.Tipo)));
        }

        return elegidos;
    }

    private static string Normalizar(string valor, TipoIdentificadorEnmascarado tipo)
    {
        if (tipo == TipoIdentificadorEnmascarado.Correo)
            return valor.ToLowerInvariant();

        var compacto = Separadores.Replace(valor, string.Empty).ToUpperInvariant();
        return tipo == TipoIdentificadorEnmascarado.DocumentoPersona && compacto.TakeWhile(char.IsDigit).Count() == 7
            ? "0" + compacto
            : compacto;
    }
}
