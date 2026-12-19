using CaeManager.Domain.Auditoria;
using CaeManager.Domain.Common;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Inbound.ContratosAcceso;

namespace CaeManager.Domain.Inbound.EvidenciasInbound;

/// <summary>Una revisión del criterio afecta a una cobertura concreta. La evidencia original permanece intacta.</summary>
public sealed class RevalidacionRequisitoInbound : EntidadConTenant, IPropiedadesSensiblesAuditoria
{
    IReadOnlyCollection<string> IPropiedadesSensiblesAuditoria.PropiedadesSensiblesAuditoria => [nameof(HuellaSha256)];

    public Guid RequisitoId { get; private set; }
    public Guid RevisionId { get; private set; }
    public Guid ParticipacionId { get; private set; }
    public Guid ContratoAccesoId { get; private set; }
    public Guid EvidenciaId { get; private set; }
    public Guid VersionEvidencia { get; private set; }
    public Guid TenantOrigenId { get; private set; }
    public Guid DocumentoOrigenId { get; private set; }
    public Guid TipoDocumentoId { get; private set; }
    public string HuellaSha256 { get; private set; } = null!;
    public DateOnly FechaEmision { get; private set; }
    public DateOnly? FechaVencimiento { get; private set; }
    public Guid SolicitadaPorUsuarioId { get; private set; }
    public DateTime SolicitadaEnUtc { get; private set; }
    private readonly List<DecisionRevalidacionInbound> _decisiones = [];
    public IReadOnlyList<DecisionRevalidacionInbound> Decisiones => _decisiones.AsReadOnly();

    private RevalidacionRequisitoInbound() { }

    public static RevalidacionRequisitoInbound Solicitar(
        Guid requisitoId, Guid revisionId, ParticipacionContratoAcceso participacion,
        EvidenciaInbound evidencia, TipoDocumento tipo, Guid usuarioId, DateTime ahoraUtc)
    {
        if (requisitoId == Guid.Empty || revisionId == Guid.Empty || usuarioId == Guid.Empty || ahoraUtc.Kind != DateTimeKind.Utc)
            throw new ArgumentException("La revalidación requiere el requisito, su revisión, el usuario y el momento en UTC.");
        if (evidencia.TenantId != participacion.TenantId || evidencia.ContratoAccesoId != participacion.ContratoAccesoId
            || evidencia.TenantOrigenId != participacion.TenantContratistaId || !participacion.EstaActiva
            || !participacion.VigenteEn(DiaDeNegocio.De(ahoraUtc)) || !participacion.AdmiteSubida(evidencia.SubidoEnUtc))
            throw new InvalidOperationException("La evidencia no corresponde a la Participación activa o no supera el corte.");
        if (tipo.TenantId != evidencia.TenantId || tipo.Id != evidencia.TipoDocumentoId || tipo.RevelaSalud || evidencia.SoloConclusionAptitud
            || evidencia.EstaEliminado || evidencia.Estado != EstadoEvidenciaInbound.Aceptada
            || evidencia.ValidadaEnUtc > ahoraUtc || evidencia.HuellaSha256 is null)
            throw new InvalidOperationException("Solo se revalida una evidencia aceptada con original identificado y sin datos de salud.");

        return new()
        {
            RequisitoId = requisitoId,
            RevisionId = revisionId,
            ParticipacionId = participacion.Id,
            ContratoAccesoId = evidencia.ContratoAccesoId,
            EvidenciaId = evidencia.Id,
            VersionEvidencia = evidencia.Version,
            TenantOrigenId = evidencia.TenantOrigenId,
            DocumentoOrigenId = evidencia.DocumentoOrigenId,
            TipoDocumentoId = evidencia.TipoDocumentoId,
            HuellaSha256 = evidencia.HuellaSha256,
            FechaEmision = evidencia.FechaEmision,
            FechaVencimiento = evidencia.FechaVencimiento,
            SolicitadaPorUsuarioId = usuarioId,
            SolicitadaEnUtc = ahoraUtc,
        };
    }

    // El llamador comprueba cartera, consentimiento, vigencia y revisión efectiva bajo bloqueo.
    public sealed record Lectura(Guid RevalidacionId, Guid RevisionId, Guid VersionEvidencia, VeredictoInbound.Objeto Original,
        Guid UsuarioLectorId, bool SubidoPorQuienLee, string HuellaNivelSha256);

    private void ComprobarLectura(Lectura lectura, Guid usuarioId, TipoVeredictoInbound tipo)
    {
        if (!EvidenciaInbound.EsHuellaSha256(lectura.HuellaNivelSha256)
            || lectura.RevalidacionId != Id || lectura.RevisionId != RevisionId || lectura.VersionEvidencia != VersionEvidencia
            || lectura.Original != new VeredictoInbound.Objeto(ContratoAccesoId, TenantOrigenId, DocumentoOrigenId,
                HuellaSha256, TipoDocumentoId, FechaEmision, FechaVencimiento))
            throw new InvalidOperationException("Ha cambiado la revisión o el original que se debe revalidar.");
        if (usuarioId == Guid.Empty || lectura.UsuarioLectorId != usuarioId)
            throw new InvalidOperationException("La lectura debe corresponder al usuario que actúa.");
        if (tipo == TipoVeredictoInbound.Validado && lectura.SubidoPorQuienLee)
            throw new InvalidOperationException("Quien subió el original no puede validarlo.");
    }

    public DecisionRevalidacionInbound Decidir(Lectura lectura, Guid usuarioId, DateTime ahoraUtc, TipoVeredictoInbound tipo,
        CausaRechazoEvidenciaInbound? causa = null, string? motivo = null)
    {
        ComprobarLectura(lectura, usuarioId, tipo);
        if (ahoraUtc < SolicitadaEnUtc || _decisiones.Any(d => d.CerradaEnUtc is null || d.CerradaEnUtc > ahoraUtc
            || d.Estado == EstadoVeredictoInbound.Materializado))
            throw new InvalidOperationException("La revalidación no está pendiente de decisión en ese momento.");
        if (!Enum.IsDefined(tipo) || (tipo == TipoVeredictoInbound.Rechazado) != causa.HasValue
            || (causa is null && motivo is not null))
            throw new ArgumentException("La decisión y los datos de rechazo no concuerdan.", nameof(tipo));

        var manual = causa is { } rechazo
            ? VeredictoInbound.Rechazar(lectura.Original, ViaVeredictoInbound.Manual, rechazo, motivo ?? "", usuarioId, ahoraUtc)
            : VeredictoInbound.Validar(lectura.Original, ViaVeredictoInbound.Manual, usuarioId, ahoraUtc);
        var decision = new DecisionRevalidacionInbound(Id, manual, lectura.HuellaNivelSha256);
        _decisiones.Add(decision);
        return decision;
    }

    public void Materializar(Guid decisionId, Lectura lectura, Guid usuarioId, DateTime ahoraUtc)
    {
        var decision = _decisiones.Single(d => d.Id == decisionId);
        ComprobarLectura(lectura, usuarioId, decision.Tipo);
        if (lectura.HuellaNivelSha256 != decision.HuellaNivelSha256)
            throw new InvalidOperationException("El nivel efectivo ha cambiado desde la decisión.");
        decision.Cerrar(usuarioId, ahoraUtc, materializar: true);
    }
}

public sealed class DecisionRevalidacionInbound : EntidadConTenant, IPropiedadesSensiblesAuditoria
{
    IReadOnlyCollection<string> IPropiedadesSensiblesAuditoria.PropiedadesSensiblesAuditoria =>
        [nameof(MotivoRechazo), nameof(HuellaNivelSha256)];

    public string HuellaNivelSha256 { get; private set; } = null!;

    public Guid RevalidacionId { get; private set; }
    public TipoVeredictoInbound Tipo { get; private set; }
    public CausaRechazoEvidenciaInbound? CausaRechazo { get; private set; }
    public string? MotivoRechazo { get; private set; }
    public Guid RegistradoPorUsuarioId { get; private set; }
    public DateTime RegistradoEnUtc { get; private set; }
    public DateTime EfectivoDesdeUtc { get; private set; }
    public EstadoVeredictoInbound Estado { get; private set; }
    public Guid? CerradaPorUsuarioId { get; private set; }
    public DateTime? CerradaEnUtc { get; private set; }

    private DecisionRevalidacionInbound() { }

    internal DecisionRevalidacionInbound(Guid revalidacionId, VeredictoInbound manual, string huellaNivelSha256)
    {
        HuellaNivelSha256 = huellaNivelSha256;
        RevalidacionId = revalidacionId;
        Tipo = manual.Tipo;
        CausaRechazo = manual.CausaRechazo;
        MotivoRechazo = manual.MotivoRechazo;
        RegistradoPorUsuarioId = manual.RegistradoPorUsuarioId;
        RegistradoEnUtc = manual.RegistradoEnUtc;
        EfectivoDesdeUtc = manual.EfectivoDesdeUtc;
        Estado = manual.Estado;
    }

    public void Deshacer(Guid usuarioId, DateTime ahoraUtc)
    {
        if (usuarioId != RegistradoPorUsuarioId || ahoraUtc < RegistradoEnUtc || ahoraUtc > EfectivoDesdeUtc)
            throw new InvalidOperationException("Solo quien decidió puede deshacer dentro de la ventana.");
        Terminar(EstadoVeredictoInbound.Deshecho, usuarioId, ahoraUtc);
    }

    public void Descartar(Guid usuarioId, DateTime ahoraUtc) => Cerrar(usuarioId, ahoraUtc, materializar: false);

    internal void Cerrar(Guid usuarioId, DateTime ahoraUtc, bool materializar)
    {
        if (ahoraUtc < EfectivoDesdeUtc.AddMicroseconds(1))
            throw new InvalidOperationException("La ventana para deshacer sigue abierta.");
        Terminar(materializar ? EstadoVeredictoInbound.Materializado : EstadoVeredictoInbound.Descartado, usuarioId, ahoraUtc);
    }

    private void Terminar(EstadoVeredictoInbound estado, Guid usuarioId, DateTime ahoraUtc)
    {
        if (usuarioId == Guid.Empty || ahoraUtc.Kind != DateTimeKind.Utc)
            throw new ArgumentException("El cierre necesita el usuario y el momento en UTC.");
        if (Estado != EstadoVeredictoInbound.EnVentana)
            throw new InvalidOperationException("Esta decisión ya está cerrada.");
        Estado = estado;
        CerradaPorUsuarioId = usuarioId;
        CerradaEnUtc = ahoraUtc;
    }
}
