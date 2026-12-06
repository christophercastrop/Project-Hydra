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

    // shortcut: solo se reconoce una plantilla sintética de rechazo, contrastar los campos con un correo real seudonimizado antes de conectar la ingesta
    public static RechazoEGestiona? Analizar(string? cuerpoTexto)
    {
        if (cuerpoTexto is null)
            return null;

        var campos = LeerCampos(cuerpoTexto).Take(5).ToArray();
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

            var etiqueta = linea[..separador].Trim();
            if (etiqueta is "Documento" or "Trabajador" or "Empresa" or "Centro" or "Motivo")
                yield return (etiqueta, linea[(separador + 1)..].Trim());
        }
    }
}
