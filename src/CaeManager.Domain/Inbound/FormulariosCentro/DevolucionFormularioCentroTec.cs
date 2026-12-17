using CaeManager.Domain.Auditoria;
using CaeManager.Domain.Common;

namespace CaeManager.Domain.Inbound.FormulariosCentro;

/// <summary>Original que el Tenant TEC declara firmado. No verifica la firma ni emite un veredicto.</summary>
public sealed class DevolucionFormularioCentroTec : EntidadConTenant, IPropiedadesSensiblesAuditoria
{
    public Guid GeneracionId { get; private set; }
    public int NumeroVersion { get; private set; }
    public Guid? AnteriorId { get; private set; }
    public bool EdicionAnterior { get; private set; }
    public string ArchivoUrl { get; private set; } = string.Empty;
    public string HuellaSha256 { get; private set; } = string.Empty;
    public Guid SubidoPorUsuarioId { get; private set; }
    public DateTime SubidoEnUtc { get; private set; }

    IReadOnlyCollection<string> IPropiedadesSensiblesAuditoria.PropiedadesSensiblesAuditoria =>
        [nameof(ArchivoUrl), nameof(HuellaSha256)];

    private DevolucionFormularioCentroTec() { }

    public static DevolucionFormularioCentroTec Registrar(GeneracionFormularioCentroTec generacion,
        DevolucionFormularioCentroTec? anterior, Guid? anteriorEsperadaId, string archivoUrl, string huellaSha256,
        Guid usuarioId, DateTime ahoraUtc)
    {
        ArgumentNullException.ThrowIfNull(generacion);
        var tenantId = generacion.TenantId;
        if (tenantId == Guid.Empty || usuarioId == Guid.Empty || ahoraUtc.Kind != DateTimeKind.Utc
            || ahoraUtc < generacion.GeneradoEnUtc || ahoraUtc < anterior?.SubidoEnUtc)
            throw new ArgumentException("La devolución exige una copia guardada, autor y fecha UTC.");
        if (anterior?.Id != anteriorEsperadaId || anterior is not null &&
            (anterior.GeneracionId != generacion.Id || anterior.TenantId != tenantId))
            throw new InvalidOperationException("La devolución que se intenta corregir ya no es la actual.");
        if (archivoUrl is not { Length: > 33 and <= 500 } || !archivoUrl.StartsWith($"{tenantId:N}/", StringComparison.Ordinal)
            || archivoUrl.Contains("..", StringComparison.Ordinal) || archivoUrl.Contains('\\') || archivoUrl.IndexOf('/', 33) >= 0
            || huellaSha256 is not { Length: 64 } || !huellaSha256.All(char.IsAsciiHexDigit))
            throw new ArgumentException("El original debe tener una huella y pertenecer al Tenant TEC.");
        var huella = huellaSha256.ToLowerInvariant();
        if (huella == generacion.HuellaSha256 || huella == anterior?.HuellaSha256
            || archivoUrl == generacion.ArchivoUrl || archivoUrl == anterior?.ArchivoUrl)
            throw new InvalidOperationException("Se necesita un original distinto de la copia generada y de su última devolución.");

        return new()
        {
            GeneracionId = generacion.Id,
            AnteriorId = anteriorEsperadaId,
            NumeroVersion = checked((anterior?.NumeroVersion ?? 0) + 1),
            ArchivoUrl = archivoUrl,
            HuellaSha256 = huella,
            SubidoPorUsuarioId = usuarioId,
            SubidoEnUtc = ahoraUtc
        };
    }
}
