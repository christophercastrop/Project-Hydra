using System.Globalization;
using CaeManager.Domain.Documentos;

namespace CaeManager.Domain.Comunicaciones;

public enum TipoEntidadRechazoEGestiona { Trabajador, Empresa }

public sealed record RechazoEGestiona(
    string DocumentoLiteral,
    TipoEntidadRechazoEGestiona TipoEntidad,
    string EntidadLiteral,
    string? CentroPlataformaLiteral,
    string MotivoLiteral,
    CausaRechazoAcreditacion? Causa);

public static class ParserRechazoEGestiona
{
    private static readonly Dictionary<string, CausaRechazoAcreditacion> CausasPorMotivo = new(StringComparer.OrdinalIgnoreCase)
    {
        ["corresponde a otro empleado"] = CausaRechazoAcreditacion.DocumentoEquivocado,
        ["sin firma"] = CausaRechazoAcreditacion.FaltaFirmaOSello
    };

    // shortcut: solo se reconocen una plantilla y señales de rechazo sintéticas, contrastar el asunto y el cuerpo con un correo real seudonimizado antes de conectar la ingesta
    public static RechazoEGestiona? Analizar(string? asunto, string? cuerpoTexto)
    {
        if (cuerpoTexto is null)
            return null;

        var asuntoIndicaRechazo = asunto is not null && CultureInfo.InvariantCulture.CompareInfo.IndexOf(
            asunto, "rechaz", CompareOptions.IgnoreCase | CompareOptions.IgnoreNonSpace) >= 0;
        if (!asuntoIndicaRechazo && !LeerCampos(cuerpoTexto).Any(c =>
            c.Etiqueta.Equals("Estado", StringComparison.OrdinalIgnoreCase)
            && c.Valor.Equals("Rechazado", StringComparison.OrdinalIgnoreCase)))
            return null;

        var campos = LeerCampos(cuerpoTexto)
            .Where(c => c.Etiqueta is "Documento" or "Trabajador" or "Empresa" or "Centro" or "Motivo")
            .Take(5).ToArray();
        if (campos.Length is < 3 or > 4
            || campos[0].Etiqueta != "Documento"
            || campos[1].Etiqueta is not ("Trabajador" or "Empresa")
            || campos[^1].Etiqueta != "Motivo"
            || (campos.Length == 4 && campos[2].Etiqueta != "Centro")
            || campos.Any(c => c.Valor.Length == 0))
            return null;

        var motivo = campos[^1].Valor;
        var motivoParaTipificar = motivo.EndsWith('.') ? motivo[..^1].TrimEnd() : motivo;
        if (motivoParaTipificar.Length == 0)
            return null;

        var tipoEntidad = campos[1].Etiqueta == "Trabajador" ? TipoEntidadRechazoEGestiona.Trabajador : TipoEntidadRechazoEGestiona.Empresa;
        var centro = campos.Length == 4 ? campos[2].Valor : null;
        CausaRechazoAcreditacion? causa = CausasPorMotivo.TryGetValue(motivoParaTipificar, out var causaTipificada)
            ? causaTipificada
            : null;
        return new RechazoEGestiona(campos[0].Valor, tipoEntidad, campos[1].Valor, centro, motivo, causa);
    }

    private static IEnumerable<(string Etiqueta, string Valor)> LeerCampos(string cuerpoTexto)
    {
        using var lector = new StringReader(cuerpoTexto);
        while (lector.ReadLine() is { } linea)
        {
            var separador = linea.IndexOf(':');
            if (separador < 0)
                continue;

            yield return (linea[..separador].Trim(), linea[(separador + 1)..].Trim());
        }
    }
}
