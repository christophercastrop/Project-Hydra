namespace CaeManager.Domain.Inbound.CoordinacionPreventiva;

public readonly record struct ParActividades(Guid Primera, Guid Segunda)
{
    internal ParActividades Normalizado() => Primera.CompareTo(Segunda) <= 0 ? this : new(Segunda, Primera);
}

public sealed record FranjaActividad(Guid CentroId, Guid? ZonaId, Guid ContratoAccesoId,
    Guid EmpresaContratistaId, Guid ActividadId, DateTime DesdeUtc, DateTime? HastaUtc)
{
    public Guid? TrabajoProgramadoId { get; init; }
}

/// <summary>Una zona desconocida obliga a comprobar dónde se realizan los trabajos.</summary>
public sealed record CoincidenciaActividades(FranjaActividad Primera, FranjaActividad Segunda,
    DateTime DesdeUtc, DateTime? HastaUtc, bool ZonaPorConfirmar);

/// <summary>IN-26. Simulación de la matriz simétrica del Centro. Los intervalos son [inicio, fin).</summary>
public static class ConcurrenciaActividades
{
    public static IEnumerable<CoincidenciaActividades> Detectar(IEnumerable<FranjaActividad> franjas,
        IEnumerable<ParActividades> incompatibilidades, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(franjas);
        ArgumentNullException.ThrowIfNull(incompatibilidades);
        var matriz = new Dictionary<Guid, HashSet<Guid>>();
        foreach (var par in incompatibilidades.Select(p => p.Normalizado()).Distinct())
        {
            ct.ThrowIfCancellationRequested();
            if (par.Primera == Guid.Empty || par.Segunda == Guid.Empty)
                throw new ArgumentException("Cada incompatibilidad exige dos Actividades.", nameof(incompatibilidades));
            Enlazar(par.Primera, par.Segunda);
            Enlazar(par.Segunda, par.Primera);
        }

        var ordenadas = franjas.Distinct().OrderBy(f => f.DesdeUtc).ThenBy(f => f.ContratoAccesoId)
            .ThenBy(f => f.EmpresaContratistaId).ThenBy(f => f.ActividadId).ThenBy(f => f.ZonaId).ThenBy(f => f.HastaUtc)
            .ThenBy(f => f.TrabajoProgramadoId);
        var abiertas = new Dictionary<(Guid Centro, Guid Actividad), List<FranjaActividad>>();
        foreach (var actual in ordenadas)
        {
            ct.ThrowIfCancellationRequested();
            if (actual.CentroId == Guid.Empty || actual.ZonaId == Guid.Empty || actual.ContratoAccesoId == Guid.Empty
                || actual.EmpresaContratistaId == Guid.Empty || actual.ActividadId == Guid.Empty
                || actual.DesdeUtc.Kind != DateTimeKind.Utc || actual.HastaUtc is { } fin &&
                (fin.Kind != DateTimeKind.Utc || fin <= actual.DesdeUtc))
                throw new ArgumentException("La franja debe identificar el trabajo y tener un intervalo UTC válido.", nameof(franjas));
            if (!matriz.TryGetValue(actual.ActividadId, out var incompatibles))
                continue;
            foreach (var actividad in incompatibles.Order())
            {
                if (!abiertas.TryGetValue((actual.CentroId, actividad), out var anteriores))
                    continue;
                anteriores.RemoveAll(f => f.HastaUtc <= actual.DesdeUtc);
                foreach (var otra in anteriores)
                {
                    ct.ThrowIfCancellationRequested();
                    if (otra.ZonaId.HasValue && actual.ZonaId.HasValue && otra.ZonaId != actual.ZonaId)
                        continue;
                    if (otra.ContratoAccesoId == actual.ContratoAccesoId && otra.EmpresaContratistaId == actual.EmpresaContratistaId
                        && otra.ActividadId == actual.ActividadId)
                        continue;
                    var hasta = otra.HastaUtc is null || actual.HastaUtc < otra.HastaUtc ? actual.HastaUtc : otra.HastaUtc;
                    yield return new(otra, actual, actual.DesdeUtc, hasta, !otra.ZonaId.HasValue || !actual.ZonaId.HasValue);
                }
            }

            var clave = (actual.CentroId, actual.ActividadId);
            if (!abiertas.TryGetValue(clave, out var lista))
                abiertas[clave] = lista = [];
            lista.Add(actual);
        }

        void Enlazar(Guid a, Guid b)
        {
            if (!matriz.TryGetValue(a, out var vecinos))
                matriz[a] = vecinos = [];
            vecinos.Add(b);
        }
    }
}
