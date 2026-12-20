using CaeManager.Domain.Auditoria;
using CaeManager.Domain.Common;

namespace CaeManager.Domain.Inbound.FormulariosCentro;

/// <summary>Una copia sin firmar del Tenant TEC. Nunca es un original general ni acredita cumplimiento.</summary>
public sealed class GeneracionFormularioCentroTec : EntidadConTenant, IPropiedadesSensiblesAuditoria
{
    public Guid TenantTceId { get; private set; }
    public Guid DestinatarioCentroId { get; private set; }
    public Guid ContratoAccesoId { get; private set; }
    public Guid EmpresaId { get; private set; }
    public Guid RequisitoId { get; private set; }
    public Guid TipoDocumentoTceId { get; private set; }
    public Guid PublicacionId { get; private set; }
    public Guid VersionOrigenId { get; private set; }
    public int NumeroVersion { get; private set; }
    public string Idioma { get; private set; } = string.Empty;
    public string ArchivoUrl { get; private set; } = string.Empty;
    public string HuellaSha256 { get; private set; } = string.Empty;
    public Guid GeneradoPorUsuarioId { get; private set; }
    public DateTime GeneradoEnUtc { get; private set; }
    public bool ConAvisos { get; private set; }
    private Guid[] _asignaciones = [];
    public Guid[] Asignaciones { get => _asignaciones.ToArray(); private set => _asignaciones = value; }

    IReadOnlyCollection<string> IPropiedadesSensiblesAuditoria.PropiedadesSensiblesAuditoria =>
        [nameof(ArchivoUrl), nameof(HuellaSha256), nameof(Asignaciones)];

    private GeneracionFormularioCentroTec() { }

    public GeneracionFormularioCentroTec(Guid tenantTecId, Guid tenantTceId, Guid destinatarioCentroId,
        Guid contratoAccesoId, Guid empresaId, Guid requisitoId, Guid tipoDocumentoTceId, Guid publicacionId,
        Guid versionOrigenId, int numeroVersion, string idioma, string archivoUrl, string huellaSha256,
        Guid generadoPorUsuarioId, DateTime generadoEnUtc, bool conAvisos, IReadOnlyList<Guid> asignaciones)
    {
        if (tenantTecId == tenantTceId || new[] { tenantTecId, tenantTceId, destinatarioCentroId, contratoAccesoId,
            empresaId, requisitoId, tipoDocumentoTceId, publicacionId, versionOrigenId, generadoPorUsuarioId }.Contains(Guid.Empty))
            throw new ArgumentException("La generación exige origen, destinatario, contrato y autor completos.");
        if (numeroVersion < 1 || generadoEnUtc.Kind != DateTimeKind.Utc)
            throw new ArgumentException("Versión o fecha de generación no válida.");
        if (archivoUrl is not { Length: > 33 and <= 500 } || !archivoUrl.StartsWith($"{tenantTecId:N}/", StringComparison.Ordinal)
            || archivoUrl.Contains("..", StringComparison.Ordinal) || archivoUrl.Contains('\\') || archivoUrl.IndexOf('/', 33) >= 0
            || huellaSha256 is not { Length: 64 } || !huellaSha256.All(char.IsAsciiHexDigit))
            throw new ArgumentException("La copia debe tener una huella y pertenecer al Tenant TEC.");
        ArgumentNullException.ThrowIfNull(asignaciones);
        var ids = asignaciones.ToArray();
        if (ids.Length > 200 || ids.Contains(Guid.Empty) || ids.Distinct().Count() != ids.Length)
            throw new ArgumentException("La selección de asignaciones no es válida.");
        TenantTceId = tenantTceId;
        DestinatarioCentroId = destinatarioCentroId;
        ContratoAccesoId = contratoAccesoId;
        EmpresaId = empresaId;
        RequisitoId = requisitoId;
        TipoDocumentoTceId = tipoDocumentoTceId;
        PublicacionId = publicacionId;
        VersionOrigenId = versionOrigenId;
        NumeroVersion = numeroVersion;
        Idioma = PublicacionFormularioCentro.NormalizarIdioma(idioma);
        ArchivoUrl = archivoUrl;
        HuellaSha256 = huellaSha256.ToLowerInvariant();
        GeneradoPorUsuarioId = generadoPorUsuarioId;
        GeneradoEnUtc = generadoEnUtc;
        ConAvisos = conAvisos;
        _asignaciones = ids;
    }
}
