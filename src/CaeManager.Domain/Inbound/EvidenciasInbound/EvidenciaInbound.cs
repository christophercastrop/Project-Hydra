using CaeManager.Domain.Auditoria;
using CaeManager.Domain.Common;

namespace CaeManager.Domain.Inbound.EvidenciasInbound;

/// <summary>
/// Copia de evidencia validada de Inbound M1 (PR 4; DN-4 (b) del 2026-10-23): lo que el Tenant del Cliente empresarial
/// valida de un Documento original del Tenant propietario de la Empresa contratista, leído por un contrato de acceso y una
/// autorización de lectura. Vive en el Tenant del Cliente empresarial, que es su Tenant propietario: la copia es suya y
/// no del Tenant de la Empresa contratista, que conserva su original.
///
/// <para>
/// <b>Procedencia sin FK hacia el otro Tenant.</b> <see cref="TenantOrigenId"/>, <see cref="DocumentoOrigenId"/>,
/// <see cref="AutorizacionId"/> y <see cref="TrabajadorOrigenId"/> son identificadores del Tenant de la Empresa contratista
/// copiados de la lectura, no claves foráneas: RLS no deja ver sus filas, y la evidencia tiene que sobrevivir a que el
/// original cambie, se sustituya o la autorización se revoque. Desde B-09a2 <see cref="AutorizacionId"/> ya no es un
/// identificador de ese Tenant en las evidencias nuevas: guarda el id del contrato de acceso propio, que es el amparo que
/// la lectura devuelve (las anteriores conservan el id de la autorización M1). Por lo mismo el sujeto es una instantánea
/// (<see cref="SujetoNombre"/>, <see cref="SujetoDocumentoIdentidad"/>). Solo <see cref="ContratoAccesoId"/> y
/// <see cref="TipoDocumentoId"/> (catálogo del Tenant del Cliente empresarial, elegido por el validador) tienen FK, las
/// dos compuestas con TenantId.
/// </para>
///
/// <para>
/// <b>Restricción médica.</b> Una evidencia <see cref="SoloConclusionAptitud"/> (el tipo elegido y el del original
/// llevan la marca) lleva la conclusión transcrita salvo en <see cref="DevolverCertificado"/>, que guarda
/// el motivo fijo sin conclusión, archivo ni huella. Las demás altas llevan el archivo (copiado al almacenamiento del Tenant del Cliente empresarial, nunca la referencia del
/// original) y su huella SHA-256: lo garantiza <see cref="Registrar"/>. Las de aptitud registradas antes del 2026-12-19 no
/// tienen archivo ni huella y siguen siendo válidas, y el CHECK <c>CK_EvidenciasInbound_ArchivoSegunConclusion</c> las admite.
/// </para>
///
/// <para>
/// <b>Estado.</b> Nace Aceptada salvo en una devolución o al materializar un rechazo previo. <see cref="Rechazar"/> permite el
/// rechazo posterior con causa y motivo obligatorios, salvo la causa Incompleto. Que un certificado de aptitud no
/// se rechaza lo deciden los Commands de Application, no esta clase.
/// <see cref="Validar"/> la devuelve a Aceptada. Revocar la autorización no toca la evidencia.
/// </para>
/// </summary>
public class EvidenciaInbound : EntidadBase, IPropiedadesSensiblesAuditoria, IEvidenciaValorable
{
    // En un certificado, la auditoría tampoco revela las fechas de la lectura médica.
    IReadOnlyCollection<string> IPropiedadesSensiblesAuditoria.PropiedadesSensiblesAuditoria => SoloConclusionAptitud
        ? [nameof(SujetoNombre), nameof(SujetoDocumentoIdentidad), nameof(ConclusionAptitud), nameof(MotivoRechazo),
            nameof(CriteriosIncumplidos), nameof(IdentidadConfirmada), nameof(FechaEmision), nameof(FechaVencimiento)]
        : [nameof(SujetoNombre), nameof(SujetoDocumentoIdentidad), nameof(ConclusionAptitud), nameof(MotivoRechazo),
            nameof(CriteriosIncumplidos), nameof(IdentidadConfirmada)];

    public const int LongitudMaximaSujetoNombre = 300;
    public const int LongitudMaximaDocumentoIdentidad = 50;
    public const int LongitudMaximaArchivoUrl = 500;
    public const int LongitudHuellaSha256 = 64;
    public const int LongitudMaximaMotivoRechazo = 1000;

    public Guid ContratoAccesoId { get; private set; }
    public Guid TenantOrigenId { get; private set; }
    /// <summary>Nulo en decisiones anteriores a la captura de criterios. Cero indica una revisión sin fallos.</summary>
    public FallosValidacionInbound? CriteriosIncumplidos { get; private set; }
    public bool? IdentidadConfirmada { get; private set; }

    public Guid DocumentoOrigenId { get; private set; }
    /// <summary>Vínculo de la lectura autorizada del Tenant TCE. Solo una nueva aceptación releva la anterior.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public Guid? EvidenciaAnteriorId { get; private set; }
    public Guid AutorizacionId { get; private set; }
    public Guid TipoDocumentoId { get; private set; }

    /// <summary>Null si el sujeto es la Empresa contratista; si no, el Trabajador en el Tenant de origen (sin FK).</summary>
    public Guid? TrabajadorOrigenId { get; private set; }

    public string SujetoNombre { get; private set; } = string.Empty;
    public string? SujetoDocumentoIdentidad { get; private set; }
    public DateOnly FechaEmision { get; private set; }
    public DateOnly? FechaVencimiento { get; private set; }

    /// <summary>Referencia del archivo copiado al almacenamiento del Tenant del Cliente empresarial. Null solo en una evidencia médica anterior al 2026-12-19.</summary>
    public string? ArchivoUrl { get; private set; }

    /// <summary>SHA-256 en hexadecimal minúsculo del binario copiado. Null solo en una evidencia médica anterior al 2026-12-19.</summary>
    public string? HuellaSha256 { get; private set; }

    public bool SoloConclusionAptitud { get; private set; }

    /// <summary>La conclusión transcrita del certificado. Solo en una evidencia médica.</summary>
    public ConclusionAptitud? ConclusionAptitud { get; private set; }

    public Guid ValidadaPorUsuarioId { get; private set; }
    public DateTime ValidadaEnUtc { get; private set; }

    /// <summary>Instante de subida de esta versión del original. Una revalidación no lo cambia.</summary>
    public DateTime? SubidoEnUtc { get; private set; }

    /// <summary>Segundo registro del mismo original tras un corte. Conserva intacta la evidencia sin fecha de subida.</summary>
    public bool EsRevalidacionPorCorte { get; private set; }

    /// <summary>
    /// La evidencia Rechazada cuya conclusión de aptitud corrige esta. Se fija al registrar y no cambia: un «No apto» rechazado
    /// sigue bloqueando mientras la última de su cadena de correcciones no esté Aceptada.
    /// </summary>
    public Guid? CorrigeEvidenciaId { get; private set; }

    public EstadoEvidenciaInbound Estado { get; private set; }
    public CausaRechazoEvidenciaInbound? CausaRechazo { get; private set; }
    public string? MotivoRechazo { get; private set; }
    public Guid? RechazadaPorUsuarioId { get; private set; }
    public DateTime? RechazadaEnUtc { get; private set; }

    private EvidenciaInbound()
    {
    }

    /// <summary>Procedencia de la lectura: de qué Tenant, Documento, autorización y contrato sale la evidencia.</summary>
    public sealed record Procedencia(Guid ContratoAccesoId, Guid TenantOrigenId, Guid DocumentoOrigenId, Guid AutorizacionId)
    {
        public RevisionValidacionInbound? Revision { get; init; }
    }

    /// <summary>Instantánea del sujeto tomada de la lectura.</summary>
    public sealed record Sujeto(Guid? TrabajadorOrigenId, string Nombre, string? DocumentoIdentidad);

    /// <summary>El archivo ya copiado al almacenamiento del Tenant del Cliente empresarial, con su huella.</summary>
    public sealed record ArchivoCopiado(string ArchivoUrl, string HuellaSha256);

    /// <summary>
    /// Registra lo validado, siempre con su <paramref name="archivo"/>. <paramref name="soloConclusionAptitud"/> exige
    /// además <paramref name="conclusion"/>; lo contrario la prohíbe. Una evidencia médica de un Trabajador exige también
    /// su documento de identidad.
    /// Si se aporta el veredicto previo, se materializa en esta misma operación.
    /// </summary>
    public static EvidenciaInbound Registrar(
        Procedencia procedencia,
        Guid tipoDocumentoId,
        Sujeto sujeto,
        DateOnly fechaEmision,
        DateOnly? fechaVencimiento,
        bool soloConclusionAptitud,
        ConclusionAptitud? conclusion,
        ArchivoCopiado? archivo,
        Guid validadaPorUsuarioId,
        DateTime validadaEnUtc,
        DateTime? subidoEnUtc = null,
        DateTime? corteRevalidacionEnUtc = null,
        VeredictoInbound? veredictoPrevio = null,
        Guid? evidenciaAnteriorId = null)
    {
        ExigirComun(procedencia, tipoDocumentoId, sujeto, fechaEmision, fechaVencimiento, validadaPorUsuarioId, subidoEnUtc, corteRevalidacionEnUtc);

        if (soloConclusionAptitud)
        {
            if (conclusion is null || !Enum.IsDefined(conclusion.Value))
                throw new InvalidOperationException("Una evidencia de solo conclusión de aptitud lleva la conclusión transcrita.");
            ExigirSujetoDelCertificado(sujeto);
        }
        else if (conclusion is not null)
        {
            throw new InvalidOperationException("Solo una evidencia de solo conclusión de aptitud lleva conclusión.");
        }

        if (archivo is null)
            throw new InvalidOperationException("La evidencia lleva el archivo copiado y su huella.");
        if (string.IsNullOrWhiteSpace(archivo.ArchivoUrl) || archivo.ArchivoUrl.Length > LongitudMaximaArchivoUrl)
            throw new ArgumentException("La referencia del archivo copiado no es válida.", nameof(archivo));
        if (!EsHuellaSha256(archivo.HuellaSha256))
            throw new ArgumentException("La huella debe ser un SHA-256 en hexadecimal minúsculo.", nameof(archivo));

        var evidencia = Nueva(procedencia, tipoDocumentoId, sujeto, fechaEmision, fechaVencimiento, validadaPorUsuarioId, validadaEnUtc,
            subidoEnUtc, corteRevalidacionEnUtc);
        evidencia.EvidenciaAnteriorId = soloConclusionAptitud ? null : evidenciaAnteriorId;
        evidencia.SoloConclusionAptitud = soloConclusionAptitud;
        evidencia.ConclusionAptitud = conclusion;
        evidencia.ArchivoUrl = archivo.ArchivoUrl;
        evidencia.HuellaSha256 = archivo.HuellaSha256;

        if (veredictoPrevio is not null)
        {
            if (soloConclusionAptitud || veredictoPrevio.ContratoAccesoId != procedencia.ContratoAccesoId
                || veredictoPrevio.DocumentoOrigenId != procedencia.DocumentoOrigenId
                || veredictoPrevio.TenantOrigenId != procedencia.TenantOrigenId
                || veredictoPrevio.TipoDocumentoId != tipoDocumentoId || veredictoPrevio.RegistradoPorUsuarioId != validadaPorUsuarioId
                || veredictoPrevio.HuellaOriginalSha256 != archivo.HuellaSha256
                || veredictoPrevio.FechaEmisionVista != fechaEmision || veredictoPrevio.FechaVencimientoVista != fechaVencimiento)
                throw new InvalidOperationException("La evidencia no corresponde al veredicto previo.");

            evidencia.CriteriosIncumplidos = veredictoPrevio.CriteriosIncumplidos;
            evidencia.IdentidadConfirmada = veredictoPrevio.IdentidadConfirmada;
            if (veredictoPrevio.Tipo == TipoVeredictoInbound.Rechazado)
                evidencia.AplicarRechazo(veredictoPrevio.CausaRechazo!.Value, veredictoPrevio.MotivoRechazo!, validadaPorUsuarioId, validadaEnUtc);
            veredictoPrevio.Materializar(evidencia.Id, validadaEnUtc);
        }

        return evidencia;
    }

    /// <summary>
    /// Devuelve un certificado de aptitud cuyas fechas no son las del documento. Nace rechazado, con un motivo fijo, y guarda
    /// lo mínimo: ni la conclusión médica ni copia del archivo. No se puede volver a validar (<see cref="Validar"/>): la
    /// Empresa contratista sube otro.
    /// </summary>
    public static EvidenciaInbound DevolverCertificado(
        Procedencia procedencia, Guid tipoDocumentoId, Sujeto sujeto, DateOnly fechaEmision, DateOnly? fechaVencimiento,
        MotivoDevolucionCertificado motivo, Guid usuarioId, DateTime momentoUtc,
        DateTime? subidoEnUtc = null, DateTime? corteRevalidacionEnUtc = null)
    {
        var literal = motivo switch
        {
            MotivoDevolucionCertificado.FechaEmision => "La fecha de emisión no coincide con la del certificado.",
            MotivoDevolucionCertificado.FechaVencimiento => "La fecha de vencimiento no coincide con la del certificado.",
            MotivoDevolucionCertificado.AmbasFechas => "Las fechas de emisión y de vencimiento no coinciden con las del certificado.",
            _ => throw new ArgumentException("El motivo de la devolución no es válido.", nameof(motivo)),
        };
        ExigirComun(procedencia, tipoDocumentoId, sujeto, fechaEmision, fechaVencimiento, usuarioId, subidoEnUtc, corteRevalidacionEnUtc);
        ExigirSujetoDelCertificado(sujeto);

        var evidencia = Nueva(procedencia, tipoDocumentoId, sujeto, fechaEmision, fechaVencimiento, usuarioId, momentoUtc,
            subidoEnUtc, corteRevalidacionEnUtc);
        evidencia.SoloConclusionAptitud = true;
        evidencia.AplicarRechazo(CausaRechazoEvidenciaInbound.DatosErroneos, literal, usuarioId, momentoUtc);
        return evidencia;
    }

    /// <summary>
    /// Rechazo con causa tipificada y motivo literal obligatorios. Solo desde Aceptada: un segundo rechazo pisaría el
    /// primero, que se conserva en estas columnas y en la auditoría de la entidad.
    /// </summary>
    public void Rechazar(CausaRechazoEvidenciaInbound causa, string motivoLiteral, Guid usuarioId, DateTime momentoUtc)
    {
        if (causa == CausaRechazoEvidenciaInbound.Incompleto)
            throw new ArgumentException("La causa del rechazo no es válida.", nameof(causa));
        AplicarRechazo(causa, motivoLiteral, usuarioId, momentoUtc);
    }

    private void AplicarRechazo(CausaRechazoEvidenciaInbound causa, string motivoLiteral, Guid usuarioId, DateTime momentoUtc)
    {
        if (!Enum.IsDefined(causa))
            throw new ArgumentException("La causa del rechazo no es válida.", nameof(causa));
        if (string.IsNullOrWhiteSpace(motivoLiteral))
            throw new ArgumentException("El motivo del rechazo es obligatorio.", nameof(motivoLiteral));
        if (motivoLiteral.Length > LongitudMaximaMotivoRechazo)
            throw new ArgumentException($"El motivo no puede superar {LongitudMaximaMotivoRechazo} caracteres.", nameof(motivoLiteral));
        ExigirId(usuarioId, "el usuario que rechaza");
        if (Estado != EstadoEvidenciaInbound.Aceptada)
            throw new InvalidOperationException("Solo una evidencia validada se rechaza.");
        if (momentoUtc < ValidadaEnUtc)
            throw new ArgumentException("El rechazo no puede ser anterior a la validación.", nameof(momentoUtc));

        Estado = EstadoEvidenciaInbound.Rechazada;
        CausaRechazo = causa;
        MotivoRechazo = motivoLiteral.Trim();
        RechazadaPorUsuarioId = usuarioId;
        RechazadaEnUtc = momentoUtc;
    }

    /// <summary>Solo se revisa la identidad en copias ordinarias de Trabajador. Las conclusiones
    /// de aptitud se valoran con su cadena de correcciones, nunca mediante esta transición.</summary>
    public bool AdmiteRevisionDeIdentidad() =>
        TrabajadorOrigenId.HasValue && !SoloConclusionAptitud && Estado == EstadoEvidenciaInbound.Aceptada;

    /// <summary>Renueva la decisión sobre la misma copia sin alterar los datos históricos del sujeto.
    /// La cola y la versión se vuelven a comprobar al guardar. Los certificados siguen su circuito propio.</summary>
    public void RevalidarIdentidad(Guid usuarioId, DateTime momentoUtc)
    {
        ExigirId(usuarioId, "el usuario que valida");
        if (!AdmiteRevisionDeIdentidad() || momentoUtc <= ValidadaEnUtc)
            throw new InvalidOperationException("La evidencia no admite la revisión de identidad.");
        ValidadaPorUsuarioId = usuarioId;
        ValidadaEnUtc = momentoUtc;
    }

    /// <summary>Vuelve a validar una evidencia rechazada. El último rechazo se conserva como hecho pasado.</summary>
    public void Validar(Guid usuarioId, DateTime momentoUtc)
    {
        ExigirId(usuarioId, "el usuario que valida");
        if (Estado != EstadoEvidenciaInbound.Rechazada)
            throw new InvalidOperationException("Solo una evidencia rechazada se vuelve a validar.");
        if (EsCertificadoDevuelto)
            throw new InvalidOperationException("Un certificado devuelto no guarda su conclusión: no se vuelve a validar.");
        if (momentoUtc < RechazadaEnUtc)
            throw new ArgumentException("La nueva validación no puede ser anterior al rechazo.", nameof(momentoUtc));

        Estado = EstadoEvidenciaInbound.Aceptada;
        ValidadaPorUsuarioId = usuarioId;
        ValidadaEnUtc = momentoUtc;
    }

    /// <summary>Un certificado de aptitud devuelto por sus fechas: rechazado y sin conclusión.</summary>
    public bool EsCertificadoDevuelto => SoloConclusionAptitud && ConclusionAptitud is null;

    public static bool EsHuellaSha256(string? huella) =>
        huella is { Length: LongitudHuellaSha256 } && huella.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');

    // Lo que se exige a toda evidencia, también a un certificado que se devuelve.
    private static void ExigirComun(
        Procedencia procedencia, Guid tipoDocumentoId, Sujeto sujeto, DateOnly fechaEmision, DateOnly? fechaVencimiento,
        Guid usuarioId, DateTime? subidoEnUtc, DateTime? corteRevalidacionEnUtc)
    {
        if (corteRevalidacionEnUtc is { } corte && !(subidoEnUtc > corte))
            throw new ArgumentException("La revalidación exige una subida posterior al corte.", nameof(subidoEnUtc));

        ArgumentNullException.ThrowIfNull(procedencia);
        ArgumentNullException.ThrowIfNull(sujeto);
        ExigirId(procedencia.ContratoAccesoId, "el contrato de acceso");
        ExigirId(procedencia.TenantOrigenId, "el Tenant de la Empresa contratista");
        ExigirId(procedencia.DocumentoOrigenId, "el Documento original");
        ExigirId(procedencia.AutorizacionId, "la autorización de lectura");
        ExigirId(tipoDocumentoId, "el tipo de documento");
        ExigirId(usuarioId, "el usuario que decide");
        if (sujeto.TrabajadorOrigenId is Guid trabajadorId)
            ExigirId(trabajadorId, "el Trabajador de origen");
        if (string.IsNullOrWhiteSpace(sujeto.Nombre))
            throw new ArgumentException("La evidencia necesita el nombre de su sujeto.", nameof(sujeto));
        if (sujeto.Nombre.Length > LongitudMaximaSujetoNombre)
            throw new ArgumentException($"El nombre del sujeto no puede superar {LongitudMaximaSujetoNombre} caracteres.", nameof(sujeto));
        if (sujeto.DocumentoIdentidad?.Length > LongitudMaximaDocumentoIdentidad)
            throw new ArgumentException(
                $"El documento de identidad no puede superar {LongitudMaximaDocumentoIdentidad} caracteres.", nameof(sujeto));
        if (fechaVencimiento is not null && fechaVencimiento < fechaEmision)
            throw new ArgumentException("El vencimiento no puede ser anterior a la emisión.", nameof(fechaVencimiento));
    }

    private static void ExigirSujetoDelCertificado(Sujeto sujeto)
    {
        if (sujeto.TrabajadorOrigenId is null)
            throw new InvalidOperationException("Una evidencia de solo conclusión de aptitud es de un Trabajador.");
        if (string.IsNullOrWhiteSpace(sujeto.DocumentoIdentidad))
            throw new InvalidOperationException(
                "Una evidencia de solo conclusión de aptitud lleva el documento de identidad del Trabajador.");
    }

    private static EvidenciaInbound Nueva(
        Procedencia procedencia, Guid tipoDocumentoId, Sujeto sujeto, DateOnly fechaEmision, DateOnly? fechaVencimiento,
        Guid usuarioId, DateTime momentoUtc, DateTime? subidoEnUtc, DateTime? corteRevalidacionEnUtc) =>
        new()
        {
            ContratoAccesoId = procedencia.ContratoAccesoId,
            TenantOrigenId = procedencia.TenantOrigenId,
            DocumentoOrigenId = procedencia.DocumentoOrigenId,
            CriteriosIncumplidos = procedencia.Revision?.Fallos,
            IdentidadConfirmada = procedencia.Revision?.IdentidadConfirmada,
            AutorizacionId = procedencia.AutorizacionId,
            TipoDocumentoId = tipoDocumentoId,
            TrabajadorOrigenId = sujeto.TrabajadorOrigenId,
            SujetoNombre = sujeto.Nombre.Trim(),
            SujetoDocumentoIdentidad = string.IsNullOrWhiteSpace(sujeto.DocumentoIdentidad) ? null : sujeto.DocumentoIdentidad.Trim(),
            FechaEmision = fechaEmision,
            FechaVencimiento = fechaVencimiento,
            ValidadaPorUsuarioId = usuarioId,
            ValidadaEnUtc = momentoUtc,
            SubidoEnUtc = subidoEnUtc,
            EsRevalidacionPorCorte = corteRevalidacionEnUtc.HasValue,
            Estado = EstadoEvidenciaInbound.Aceptada,
        };

    private static void ExigirId(Guid id, string que)
    {
        if (id == Guid.Empty)
            throw new ArgumentException($"La evidencia necesita {que}.");
    }
}

/// <summary>Conclusión de un certificado de aptitud médica, la única parte que se transcribe.</summary>
public enum ConclusionAptitud
{
    Apto = 0,
    AptoConRestricciones = 1,
    NoApto = 2
}
