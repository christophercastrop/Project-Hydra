using CaeManager.Domain.Auditoria;
using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.ContratosAcceso;

namespace CaeManager.Domain.Inbound.AccesoFisico;

/// <summary>Referencia que la gestión del Tenant TCE debe reconstruir desde la Asignación individual confirmada y vigente.</summary>
public sealed record AsignacionParaExcepcion(Guid Id, Guid TenantTceId, Guid CentroId, Guid ContratoAccesoId,
    Guid TenantTecId, Guid TrabajadorId);

public enum EstadoSolicitudExcepcion
{
    Pendiente = 1, AutorizadaSinComenzar, AutorizadaEnFranja, Denegada, Retirada, Caducada, VinculoModificado
}

/// <summary>
/// Decisión humana del Tenant TCE para una franja concreta. Nunca equivale a Aptitud, credencial o entrada.
/// La caducidad se deriva del reloj. La retirada conserva la decisión previa y ambos actores.
/// </summary>
public sealed class SolicitudExcepcionAcceso : EntidadConTenant, IPropiedadesSensiblesAuditoria
{
    public const int LongitudMotivo = 500;
    public Guid CentroId { get; private set; }
    public Guid ContratoAccesoId { get; private set; }
    public Guid VersionContrato { get; private set; }
    public Guid ParticipacionId { get; private set; }
    public Guid AsignacionId { get; private set; }
    public Guid TenantOrigenId { get; private set; }
    public Guid TrabajadorOrigenId { get; private set; }
    public DateTime DesdeUtc { get; private set; }
    public DateTime HastaUtc { get; private set; }
    public string Motivo { get; private set; } = null!;
    public Guid SolicitadaPorUsuarioId { get; private set; }
    public DateTime SolicitadaEnUtc { get; private set; }
    public bool? Autorizada { get; private set; }
    public Guid? DecididaPorUsuarioId { get; private set; }
    public DateTime? DecididaEnUtc { get; private set; }
    public string? MotivoDecision { get; private set; }
    public Guid? RetiradaPorUsuarioId { get; private set; }
    public DateTime? RetiradaEnUtc { get; private set; }
    public string? MotivoRetirada { get; private set; }

    IReadOnlyCollection<string> IPropiedadesSensiblesAuditoria.PropiedadesSensiblesAuditoria =>
        [nameof(AsignacionId), nameof(TenantOrigenId), nameof(TrabajadorOrigenId), nameof(Motivo),
            nameof(MotivoDecision), nameof(MotivoRetirada)];

    private SolicitudExcepcionAcceso() { }

    public SolicitudExcepcionAcceso(ContratoAcceso contrato, AsignacionParaExcepcion asignacion, Guid participacionId,
        DateTime desdeUtc, DateTime hastaUtc, string motivo, Guid actor, DateTime ahoraUtc)
    {
        if (desdeUtc.Kind != DateTimeKind.Utc || hastaUtc.Kind != DateTimeKind.Utc || ahoraUtc.Kind != DateTimeKind.Utc
            || desdeUtc < ahoraUtc || hastaUtc <= desdeUtc || actor == Guid.Empty || participacionId == Guid.Empty
            || asignacion.Id == Guid.Empty || asignacion.TrabajadorId == Guid.Empty || asignacion.TenantTecId == Guid.Empty)
            throw new ArgumentException("Revisa la franja, el autor y la Asignación individual.");
        CentroId = contrato.CentroId;
        ContratoAccesoId = contrato.Id;
        VersionContrato = contrato.Version;
        ParticipacionId = participacionId;
        AsignacionId = asignacion.Id;
        TenantOrigenId = asignacion.TenantTecId;
        TrabajadorOrigenId = asignacion.TrabajadorId;
        DesdeUtc = desdeUtc;
        HastaUtc = hastaUtc;
        SolicitadaEnUtc = ahoraUtc;
        SolicitadaPorUsuarioId = actor;
        Motivo = RevisarMotivo(motivo);
        if (!Coincide(contrato, asignacion))
            throw new InvalidOperationException("Revisa el contrato, la Participación y la Asignación individual.");
    }

    private bool Coincide(ContratoAcceso contrato, AsignacionParaExcepcion? confirmada)
    {
        if (confirmada is null || confirmada.Id != AsignacionId || confirmada.TenantTceId != contrato.TenantId
            || confirmada.ContratoAccesoId != ContratoAccesoId || confirmada.CentroId != CentroId
            || confirmada.TenantTecId != TenantOrigenId || confirmada.TrabajadorId != TrabajadorOrigenId
            || contrato.Id != ContratoAccesoId || contrato.CentroId != CentroId || contrato.Version != VersionContrato
            || TenantId != Guid.Empty && TenantId != contrato.TenantId || contrato.Estado != EstadoContratoAcceso.Activo)
            return false;
        bool Vigente(DateOnly dia) => contrato.VigenteEn(dia)
            && contrato.ParticipacionVigenteDe(TenantOrigenId, dia)?.Id == ParticipacionId;
        return Vigente(DiaDeNegocio.De(DesdeUtc)) && Vigente(DiaDeNegocio.De(HastaUtc.AddTicks(-1)));
    }

    public EstadoSolicitudExcepcion Estado(ContratoAcceso contrato, AsignacionParaExcepcion? confirmada, DateTime ahoraUtc)
    {
        RevisarInstante(ahoraUtc);
        if (RetiradaEnUtc.HasValue) return EstadoSolicitudExcepcion.Retirada;
        if (Autorizada is false) return EstadoSolicitudExcepcion.Denegada;
        if (ahoraUtc >= HastaUtc) return EstadoSolicitudExcepcion.Caducada;
        if (!Coincide(contrato, confirmada)) return EstadoSolicitudExcepcion.VinculoModificado;
        if (!Autorizada.HasValue) return EstadoSolicitudExcepcion.Pendiente;
        return ahoraUtc < DesdeUtc ? EstadoSolicitudExcepcion.AutorizadaSinComenzar : EstadoSolicitudExcepcion.AutorizadaEnFranja;
    }

    public void Decidir(ContratoAcceso contrato, AsignacionParaExcepcion confirmada, bool autorizar,
        string motivo, Guid actor, DateTime ahoraUtc)
    {
        if (actor == Guid.Empty || Estado(contrato, confirmada, ahoraUtc) != EstadoSolicitudExcepcion.Pendiente)
            throw new InvalidOperationException("La solicitud ya no admite una decisión.");
        MotivoDecision = RevisarMotivo(motivo);
        Autorizada = autorizar;
        DecididaPorUsuarioId = actor;
        DecididaEnUtc = ahoraUtc;
    }

    public void Retirar(string motivo, Guid actor, DateTime ahoraUtc)
    {
        RevisarInstante(ahoraUtc);
        if (actor == Guid.Empty || RetiradaEnUtc.HasValue || Autorizada is false || ahoraUtc >= HastaUtc)
            throw new InvalidOperationException("La solicitud ya no admite una retirada.");
        MotivoRetirada = RevisarMotivo(motivo);
        RetiradaPorUsuarioId = actor;
        RetiradaEnUtc = ahoraUtc;
    }

    private void RevisarInstante(DateTime ahoraUtc)
    {
        if (ahoraUtc.Kind != DateTimeKind.Utc || ahoraUtc < (RetiradaEnUtc ?? DecididaEnUtc ?? SolicitadaEnUtc))
            throw new ArgumentException("Revisa la hora de la solicitud.");
    }

    private static string RevisarMotivo(string motivo)
    {
        if (string.IsNullOrWhiteSpace(motivo) || motivo.Trim().Length > LongitudMotivo || motivo.Any(char.IsControl))
            throw new ArgumentException("Indica el motivo de la excepción en una línea.");
        return motivo.Trim();
    }
}
