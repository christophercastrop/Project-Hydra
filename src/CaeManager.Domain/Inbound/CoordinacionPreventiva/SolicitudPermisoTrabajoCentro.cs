using CaeManager.Domain.Auditoria;
using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.ContratosAcceso;

namespace CaeManager.Domain.Inbound.CoordinacionPreventiva;

public enum TipoPermisoTrabajo { EnCaliente = 1, EnAltura, EspacioConfinado, Electrico }

public enum EstadoSolicitudPermisoTrabajo { PendienteDeRevision, TrabajoModificado, Caducada, Retirada }

/// <summary>Petición individual vinculada al trabajo original. Ningún estado habilita el acceso.</summary>
public sealed class SolicitudPermisoTrabajoCentro : EntidadConTenant, IPropiedadesSensiblesAuditoria
{
    public Guid CentroId { get; private set; }
    public Guid ZonaId { get; private set; }
    public Guid TrabajoId { get; private set; }
    public Guid VersionTrabajo { get; private set; }
    public Guid ContratoAccesoId { get; private set; }
    public Guid ParticipacionId { get; private set; }
    public Guid TenantOrigenId { get; private set; }
    public Guid TrabajadorOrigenId { get; private set; }
    public TipoPermisoTrabajo Tipo { get; private set; }
    public DateTime DesdeUtc { get; private set; }
    public DateTime HastaUtc { get; private set; }
    public Guid SolicitadaPorUsuarioId { get; private set; }
    public DateTime SolicitadaEnUtc { get; private set; }
    public Guid? RetiradaPorUsuarioId { get; private set; }
    public DateTime? RetiradaEnUtc { get; private set; }

    IReadOnlyCollection<string> IPropiedadesSensiblesAuditoria.PropiedadesSensiblesAuditoria =>
        [nameof(TenantOrigenId), nameof(TrabajadorOrigenId)];

    private SolicitudPermisoTrabajoCentro() { }

    public SolicitudPermisoTrabajoCentro(TrabajoProgramadoCentro trabajo, Guid versionTrabajo,
        ContratoAcceso contrato, ActividadContrato actividad, ZonaTrabajoCentro zona,
        Guid trabajadorOrigenId, TipoPermisoTrabajo tipo,
        DateTime desdeUtc, DateTime hastaUtc, Guid actor, DateTime ahoraUtc)
    {
        if (actor == Guid.Empty || trabajadorOrigenId == Guid.Empty || !Enum.IsDefined(tipo)
            || ahoraUtc.Kind != DateTimeKind.Utc || desdeUtc.Kind != DateTimeKind.Utc || hastaUtc.Kind != DateTimeKind.Utc
            || desdeUtc.Ticks % 10 != 0 || hastaUtc.Ticks % 10 != 0 || desdeUtc >= hastaUtc
            || desdeUtc < ahoraUtc || desdeUtc < trabajo.DesdeUtc || hastaUtc > trabajo.HastaUtc)
            throw new ArgumentException("Revisa el Trabajador, el tipo de permiso y la franja solicitada.");
        var participacion = contrato.Participaciones.SingleOrDefault(p => p.Id == trabajo.ParticipacionContratoAccesoId);
        if (trabajo.Version != versionTrabajo || ahoraUtc < trabajo.ModificadoEnUtc || participacion is null
            || !trabajo.SigueVigente(contrato, participacion, actividad, zona)
            || participacion.TenantContratistaId is not { } origen || origen == Guid.Empty
            || contrato.ParticipacionVigenteDe(origen, DiaDeNegocio.De(desdeUtc))?.Id != participacion.Id
            || contrato.ParticipacionVigenteDe(origen, DiaDeNegocio.De(hastaUtc.AddTicks(-1)))?.Id != participacion.Id)
            throw new InvalidOperationException("Revisa la versión del trabajo y la Participación vinculada al Tenant TEC.");
        CentroId = trabajo.CentroId;
        ZonaId = trabajo.ZonaId;
        TrabajoId = trabajo.Id;
        VersionTrabajo = versionTrabajo;
        ContratoAccesoId = trabajo.ContratoAccesoId;
        ParticipacionId = participacion.Id;
        TenantOrigenId = origen;
        TrabajadorOrigenId = trabajadorOrigenId;
        Tipo = tipo;
        DesdeUtc = desdeUtc;
        HastaUtc = hastaUtc;
        SolicitadaPorUsuarioId = actor;
        SolicitadaEnUtc = ahoraUtc;
    }

    public EstadoSolicitudPermisoTrabajo Estado(TrabajoProgramadoCentro trabajo, DateTime ahoraUtc)
    {
        if (trabajo.Id != TrabajoId || trabajo.CentroId != CentroId || ahoraUtc.Kind != DateTimeKind.Utc || ahoraUtc < SolicitadaEnUtc)
            throw new ArgumentException("Revisa el trabajo y la hora de consulta.");
        if (RetiradaEnUtc.HasValue)
            return EstadoSolicitudPermisoTrabajo.Retirada;
        if (ahoraUtc >= HastaUtc)
            return EstadoSolicitudPermisoTrabajo.Caducada;
        return trabajo.CanceladoEnUtc.HasValue || trabajo.Version != VersionTrabajo
            ? EstadoSolicitudPermisoTrabajo.TrabajoModificado
            : EstadoSolicitudPermisoTrabajo.PendienteDeRevision;
    }

    public void Retirar(Guid actor, DateTime ahoraUtc)
    {
        if (actor == Guid.Empty || ahoraUtc.Kind != DateTimeKind.Utc || ahoraUtc < SolicitadaEnUtc
            || ahoraUtc >= HastaUtc || RetiradaEnUtc.HasValue)
            throw new InvalidOperationException("La solicitud no admite esta retirada.");
        RetiradaPorUsuarioId = actor;
        RetiradaEnUtc = ahoraUtc;
    }
}
