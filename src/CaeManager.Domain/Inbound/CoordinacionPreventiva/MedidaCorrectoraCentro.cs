using CaeManager.Domain.Auditoria;
using CaeManager.Domain.Common;

namespace CaeManager.Domain.Inbound.CoordinacionPreventiva;

public sealed class MedidaCorrectoraCentro : EntidadConTenant, IPropiedadesSensiblesAuditoria
{
    public Guid SucesoId { get; private set; }
    public string Medida { get; private set; } = string.Empty;
    public Guid CreadaPorUsuarioId { get; private set; }
    public DateTime CreadaEnUtc { get; private set; }
    public string? Evidencia { get; private set; }
    public Guid? ResueltaPorUsuarioId { get; private set; }
    public DateTime? ResueltaEnUtc { get; private set; }
    IReadOnlyCollection<string> IPropiedadesSensiblesAuditoria.PropiedadesSensiblesAuditoria =>
        [nameof(Medida), nameof(Evidencia)];

    private MedidaCorrectoraCentro() { }

    internal MedidaCorrectoraCentro(Guid sucesoId, string medida, Guid actor, DateTime ahoraUtc)
    {
        SucesoId = sucesoId;
        Medida = medida;
        CreadaPorUsuarioId = actor;
        CreadaEnUtc = ahoraUtc;
    }

    internal void Resolver(string evidencia, Guid actor, DateTime ahoraUtc)
    {
        Evidencia = evidencia;
        ResueltaPorUsuarioId = actor;
        ResueltaEnUtc = ahoraUtc;
    }
}
