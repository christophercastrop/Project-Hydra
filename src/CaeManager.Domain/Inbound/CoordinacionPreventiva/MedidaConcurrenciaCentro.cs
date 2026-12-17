using CaeManager.Domain.Auditoria;
using CaeManager.Domain.Common;

namespace CaeManager.Domain.Inbound.CoordinacionPreventiva;

/// <summary>Una medida acordada se refiere solo al solapamiento de dos versiones de trabajo y una revisión de matriz.</summary>
public sealed class MedidaConcurrenciaCentro : EntidadConTenant, IPropiedadesSensiblesAuditoria
{
    IReadOnlyCollection<string> IPropiedadesSensiblesAuditoria.PropiedadesSensiblesAuditoria => [nameof(Medida)];
    public const int LongitudMaxima = 1000;
    public Guid CentroId { get; private set; }
    public Guid ZonaId { get; private set; }
    public Guid MatrizId { get; private set; }
    public Guid PrimerTrabajoId { get; private set; }
    public Guid PrimeraVersion { get; private set; }
    public Guid SegundoTrabajoId { get; private set; }
    public Guid SegundaVersion { get; private set; }
    public DateTime DesdeUtc { get; private set; }
    public DateTime HastaUtc { get; private set; }
    public string Medida { get; private set; } = string.Empty;
    public Guid AcordadaPorUsuarioId { get; private set; }
    public DateTime AcordadaEnUtc { get; private set; }

    private MedidaConcurrenciaCentro() { }

    public static MedidaConcurrenciaCentro Acordar(MatrizConcurrenciaCentro matriz, TrabajoProgramadoCentro primero,
        TrabajoProgramadoCentro segundo, string medida, Guid actor, DateTime ahoraUtc)
    {
        if (actor == Guid.Empty || ahoraUtc.Kind != DateTimeKind.Utc || string.IsNullOrWhiteSpace(medida)
            || medida.Length > LongitudMaxima || medida.Any(char.IsControl))
            throw new ArgumentException("Revisa el texto de la medida, el actor y la hora del acuerdo.");
        if (primero.Id.CompareTo(segundo.Id) > 0)
            (primero, segundo) = (segundo, primero);
        if (primero.TenantId != matriz.TenantId || segundo.TenantId != matriz.TenantId
            || primero.CentroId != matriz.CentroId || segundo.CentroId != matriz.CentroId
            || primero.CanceladoEnUtc.HasValue || segundo.CanceladoEnUtc.HasValue
            || ahoraUtc < matriz.ConfiguradaEnUtc || ahoraUtc < primero.ModificadoEnUtc || ahoraUtc < segundo.ModificadoEnUtc)
            throw new InvalidOperationException("La planificación ha cambiado.");
        var cruce = ConcurrenciaActividades.Detectar([Franja(primero), Franja(segundo)], matriz.Pares()).SingleOrDefault();
        if (cruce?.HastaUtc is not { } fin || fin <= ahoraUtc)
            throw new InvalidOperationException("Ya no existe una coincidencia pendiente.");
        return new()
        {
            CentroId = matriz.CentroId,
            ZonaId = primero.ZonaId,
            MatrizId = matriz.Id,
            PrimerTrabajoId = primero.Id,
            PrimeraVersion = primero.Version,
            SegundoTrabajoId = segundo.Id,
            SegundaVersion = segundo.Version,
            DesdeUtc = cruce.DesdeUtc,
            HastaUtc = fin,
            Medida = medida.Trim(),
            AcordadaPorUsuarioId = actor,
            AcordadaEnUtc = ahoraUtc,
        };

        static FranjaActividad Franja(TrabajoProgramadoCentro t) =>
            new(t.CentroId, t.ZonaId, t.ContratoAccesoId, t.EmpresaContratistaId, t.ActividadId, t.DesdeUtc, t.HastaUtc);
    }
}
