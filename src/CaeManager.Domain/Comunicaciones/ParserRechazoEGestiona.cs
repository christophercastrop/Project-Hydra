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

    // shortcut: solo se reconoce la plantilla sintética de un rechazo por correo, contrastar asunto y campos con una plantilla anonimizada del piloto antes de conectar la ingesta
    public static RechazoEGestiona? Analizar(string? asunto, string? cuerpoTexto)
    {
        if (!string.Equals(asunto, "Documento rechazado", StringComparison.OrdinalIgnoreCase) || cuerpoTexto is null)
            return null;

        using var lector = new StringReader(cuerpoTexto);
        var documento = LeerCampo(lector.ReadLine(), "Documento: ");
        var lineaEntidad = lector.ReadLine();
        var trabajador = LeerCampo(lineaEntidad, "Trabajador: ");
        var entidad = trabajador ?? LeerCampo(lineaEntidad, "Empresa: ");

        var lineaCentroOMotivo = lector.ReadLine();
        var centro = LeerCampo(lineaCentroOMotivo, "Centro: ");
        var motivo = LeerCampo(centro is null ? lineaCentroOMotivo : lector.ReadLine(), "Motivo: ");

        if (documento is null || entidad is null || motivo is null || lector.ReadLine() is not null)
            return null;

        var tipoEntidad = trabajador is null ? TipoEntidadRechazoEGestiona.Empresa : TipoEntidadRechazoEGestiona.Trabajador;
        CausaRechazoAcreditacion? causa = CausasPorMotivo.TryGetValue(motivo.Trim(), out var causaTipificada)
            ? causaTipificada
            : null;
        return new RechazoEGestiona(documento, tipoEntidad, entidad, centro, motivo, causa);
    }

    private static string? LeerCampo(string? linea, string etiqueta)
    {
        if (linea is null || !linea.StartsWith(etiqueta, StringComparison.Ordinal))
            return null;

        var valor = linea[etiqueta.Length..];
        return string.IsNullOrWhiteSpace(valor) ? null : valor;
    }
}
