using CaeManager.Domain.Inbound.CoordinacionPreventiva;

namespace CaeManager.Application.Inbound.AccesoFisico.Presentes;

public enum MotivoTramoCentro { Reunion = 1, Presupuesto, Auditoria, Trabajo }
public enum RecorridoDeclaradoCentro { Oficina = 1, ItinerarioProtegido, ZonaOperativa, ZonaPeligrosaDeMaquina }
public enum RevisionTramoCentro { RevisarVisitaConAnfitrion, RevisarConResponsableDeZona, RevisarTrabajo, FueraDelPaseDeVisita, ZonaParalizada }

/// <summary>El recorrido es una declaración para planificar. Nunca acredita la protección de una ruta.</summary>
public sealed record TramoRecorridoCentro(Guid ZonaId, Guid VersionZona, DateTime DesdeUtc, DateTime HastaUtc,
    MotivoTramoCentro Motivo, RecorridoDeclaradoCentro Recorrido, bool? ManipulaEquipos);

public sealed record SimulacionRecorridoCentro(IReadOnlyList<TramoRecorridoCentro> Tramos);
public sealed record RevisionDeTramoDto(int Orden, Guid ZonaId, RevisionTramoCentro Revision,
    int TrabajosCoincidentes, int TrabajosPorRevisar, bool MatrizDisponible, bool HayIncompatibilidadEntreTrabajos,
    bool CambiaRecorrido, bool RevisarDocumentacionDeTrabajo);

/// <summary>
/// Previa interna del Tenant TCE sin identidades, decisiones de aptitud ni exenciones. Las coincidencias
/// son entre trabajos conocidos del Centro. Una visita sin trabajo no se convierte en una Actividad ficticia.
/// </summary>
internal static class RevisarRecorridoCentro
{
    internal static IReadOnlyList<RevisionDeTramoDto>? Simular(SimulacionRecorridoCentro solicitud,
        DateTime inicio, DateTime fin, IReadOnlyList<ZonaTrabajoCentro> zonas, IReadOnlyList<TrabajoPrevistoDto> trabajos,
        IReadOnlyList<FranjaActividad> franjas, IReadOnlyList<ParActividades>? pares, IReadOnlySet<Guid> paralizadas,
        CancellationToken ct)
    {
        if (solicitud.Tramos is not { Count: > 0 and <= 32 })
            return null;
        var porZona = zonas.ToDictionary(z => z.Id);
        var previstos = trabajos.ToLookup(t => t.ZonaId);
        var vigentes = franjas.ToLookup(f => f.ZonaId);
        var resultado = new List<RevisionDeTramoDto>();
        TramoRecorridoCentro? anterior = null;
        foreach (var t in solicitud.Tramos)
        {
            ct.ThrowIfCancellationRequested();
            if (t is null || t.ZonaId == Guid.Empty || t.VersionZona == Guid.Empty
                || !porZona.TryGetValue(t.ZonaId, out var zona) || zona.RetiradaEnUtc is not null || zona.Version != t.VersionZona
                || !Enum.IsDefined(t.Motivo) || !Enum.IsDefined(t.Recorrido) || t.ManipulaEquipos is not bool manipula
                || t.DesdeUtc.Kind != DateTimeKind.Utc || t.HastaUtc.Kind != DateTimeKind.Utc
                || t.DesdeUtc < (anterior?.HastaUtc ?? inicio) || t.HastaUtc <= t.DesdeUtc || t.HastaUtc > fin)
                return null;

            var presentes = previstos[t.ZonaId].Where(p => p.DesdeUtc < t.HastaUtc && p.HastaUtc > t.DesdeUtc).ToArray();
            var coinciden = vigentes[t.ZonaId].Where(f => f.DesdeUtc < t.HastaUtc && f.HastaUtc > t.DesdeUtc);
            var incompatibles = pares is { Count: > 0 } && ConcurrenciaActividades.Detectar(coinciden, pares, ct).Any();
            var fueraDeVisita = manipula || t.Recorrido == RecorridoDeclaradoCentro.ZonaPeligrosaDeMaquina;
            var revisarTrabajo = fueraDeVisita || t.Motivo is MotivoTramoCentro.Trabajo or MotivoTramoCentro.Auditoria;
            var revision = paralizadas.Contains(t.ZonaId) ? RevisionTramoCentro.ZonaParalizada
                : fueraDeVisita ? RevisionTramoCentro.FueraDelPaseDeVisita
                : revisarTrabajo ? RevisionTramoCentro.RevisarTrabajo
                : t.Recorrido != RecorridoDeclaradoCentro.Oficina || presentes.Length > 0
                    ? RevisionTramoCentro.RevisarConResponsableDeZona
                : RevisionTramoCentro.RevisarVisitaConAnfitrion;
            var cambia = anterior is not null && (anterior.ZonaId != t.ZonaId || anterior.Recorrido != t.Recorrido
                || anterior.Motivo != t.Motivo || anterior.ManipulaEquipos != t.ManipulaEquipos);
            resultado.Add(new(resultado.Count + 1, t.ZonaId, revision, presentes.Length,
                presentes.Count(p => p.RequiereRevision), pares is not null, incompatibles, cambia, revisarTrabajo));
            anterior = t;
        }
        return resultado;
    }
}
