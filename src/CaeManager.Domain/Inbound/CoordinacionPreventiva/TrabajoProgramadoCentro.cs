using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.ContratosAcceso;

namespace CaeManager.Domain.Inbound.CoordinacionPreventiva;

/// <summary>Intervalo previsto [inicio, fin) para una Participación y una Actividad concretas del contrato.</summary>
public sealed class TrabajoProgramadoCentro : EntidadConTenant, IVersionable
{
    public Guid CentroId { get; private set; }
    public Guid ZonaId { get; private set; }
    public Guid ContratoAccesoId { get; private set; }
    public Guid ParticipacionContratoAccesoId { get; private set; }
    public Guid EmpresaContratistaId { get; private set; }
    public Guid ActividadContratoId { get; private set; }
    public Guid ActividadId { get; private set; }
    public DateTime DesdeUtc { get; private set; }
    public DateTime HastaUtc { get; private set; }
    public Guid Version { get; private set; } = Guid.NewGuid();
    public DateTime? CanceladoEnUtc { get; private set; }
    public Guid ModificadoPorUsuarioId { get; private set; }
    public DateTime ModificadoEnUtc { get; private set; }

    private TrabajoProgramadoCentro() { }

    public TrabajoProgramadoCentro(ContratoAcceso contrato, ParticipacionContratoAcceso participacion, ActividadContrato actividad,
        ZonaTrabajoCentro zona, DateTime desdeUtc, DateTime hastaUtc, Guid actor, DateTime ahoraUtc)
    {
        CentroId = contrato.CentroId;
        ContratoAccesoId = contrato.Id;
        ParticipacionContratoAccesoId = participacion.Id;
        EmpresaContratistaId = participacion.EmpresaContratistaId;
        ActividadContratoId = actividad.Id;
        ActividadId = actividad.ActividadId;
        Reprogramar(contrato, participacion, actividad, zona, desdeUtc, hastaUtc, actor, ahoraUtc);
    }

    public void Reprogramar(ContratoAcceso contrato, ParticipacionContratoAcceso participacion, ActividadContrato actividad,
        ZonaTrabajoCentro zona, DateTime desdeUtc, DateTime hastaUtc, Guid actor, DateTime ahoraUtc)
    {
        if (desdeUtc.Kind != DateTimeKind.Utc || hastaUtc.Kind != DateTimeKind.Utc
            || desdeUtc <= ahoraUtc || desdeUtc >= hastaUtc || hastaUtc == DateTime.MaxValue
            || desdeUtc.Ticks % 10 != 0 || hastaUtc.Ticks % 10 != 0)
            throw new ArgumentException("La franja debe ser futura y tener inicio y fin UTC válidos.");
        if (!Cubre(contrato, participacion, actividad, zona, desdeUtc, hastaUtc))
            throw new InvalidOperationException("La zona o las vigencias no cubren la franja solicitada.");
        Registrar(actor, ahoraUtc);
        ZonaId = zona.Id;
        DesdeUtc = desdeUtc;
        HastaUtc = hastaUtc;
    }

    public bool SigueVigente(ContratoAcceso contrato, ParticipacionContratoAcceso participacion,
        ActividadContrato actividad, ZonaTrabajoCentro zona) =>
        CanceladoEnUtc is null && ZonaId == zona.Id && Cubre(contrato, participacion, actividad, zona, DesdeUtc, HastaUtc);

    private bool Cubre(ContratoAcceso contrato, ParticipacionContratoAcceso participacion, ActividadContrato actividad,
        ZonaTrabajoCentro zona, DateTime desde, DateTime hasta)
    {
        var inicio = DiaDeNegocio.De(desde);
        var fin = DiaDeNegocio.De(hasta.AddTicks(-1));
        return contrato.Id == ContratoAccesoId && contrato.CentroId == CentroId && zona.CentroId == CentroId
            && zona.RetiradaEnUtc is null && contrato.Estado == EstadoContratoAcceso.Activo
            && contrato.VigenteEn(inicio) && contrato.VigenteEn(fin)
            && participacion.Id == ParticipacionContratoAccesoId && participacion.ContratoAccesoId == contrato.Id
            && participacion.EmpresaContratistaId == EmpresaContratistaId
            && participacion.VigenteEn(inicio) && participacion.VigenteEn(fin)
            && actividad.Id == ActividadContratoId && actividad.ActividadId == ActividadId
            && actividad.ContratoAccesoId == contrato.Id && !actividad.EstaEliminado
            && actividad.EstaVigenteEn(inicio) && actividad.EstaVigenteEn(fin);
    }

    public void Cancelar(Guid actor, DateTime ahoraUtc)
    {
        Registrar(actor, ahoraUtc);
        CanceladoEnUtc = ahoraUtc;
    }

    private void Registrar(Guid actor, DateTime ahoraUtc)
    {
        if (actor == Guid.Empty || ahoraUtc.Kind != DateTimeKind.Utc || ahoraUtc < ModificadoEnUtc
            || CanceladoEnUtc.HasValue || DesdeUtc != default && DesdeUtc <= ahoraUtc)
            throw new InvalidOperationException("Solo se pueden modificar trabajos pendientes de inicio.");
        ModificadoPorUsuarioId = actor;
        ModificadoEnUtc = ahoraUtc;
        Version = Guid.NewGuid();
    }
}
