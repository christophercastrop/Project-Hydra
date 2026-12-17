using CaeManager.Application.Inbound.ContratosAcceso.PendientesValidacion;
using CaeManager.Domain.Inbound.PendientesValidacion;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Inbound.ContratosAcceso.Queries.ObtenerColaValidacionInbound;

public enum InicioPlazoValidacionInbound
{
    Indexacion = 1,
    SubidaOriginal = 2,
}

public readonly record struct SubidaParaPriorizarInbound(Guid ContratoAccesoId, Guid DocumentoOrigenId, DateTime SubidoUtc);

/// <summary>IN-15. Simulación interactiva de tiempo transcurrido continuo, sin calendario laboral ni cambio de política.</summary>
public sealed record SimulacionPlazosValidacionInbound(InicioPlazoValidacionInbound Desde, TimeSpan Ordinario,
    TimeSpan Urgente, IReadOnlyList<SubidaParaPriorizarInbound> Urgencias)
{
    internal void Comprobar()
    {
        if (!Enum.IsDefined(Desde) || Urgente <= TimeSpan.Zero || Ordinario <= Urgente || Urgencias is null
            || Urgencias.Any(u => u.ContratoAccesoId == Guid.Empty || u.DocumentoOrigenId == Guid.Empty
                || u.SubidoUtc.Kind != DateTimeKind.Utc || u.SubidoUtc.Ticks == 0))
            throw new ArgumentException("Indique una referencia temporal, dos plazos positivos y una urgencia más breve.");
    }
}

public sealed record PreviaPlazoValidacionInbound(bool Urgente, InicioPlazoValidacionInbound Desde,
    DateTime? InicioUtc, DateTime? LimiteUtc, bool? PlazoAgotado, bool RequiereOtroGestorCae);

internal sealed class PlanificadorValidacionInbound
{
    private readonly SimulacionPlazosValidacionInbound _regla;
    private readonly DateTime _corte;
    private readonly HashSet<SubidaParaPriorizarInbound> _urgencias;
    private readonly Dictionary<(Guid Contrato, Guid Documento), EntradaIndice> _entradas;

    private sealed record EntradaIndice(Guid Contrato, Guid Documento, Guid? Trabajador, Guid? Tipo,
        DateTime? Subida, DateTime Indexada);

    private PlanificadorValidacionInbound(SimulacionPlazosValidacionInbound regla, DateTime corte, List<EntradaIndice> entradas)
    {
        _regla = regla;
        _corte = corte;
        _urgencias = regla.Urgencias.ToHashSet();
        _entradas = entradas.GroupBy(e => (e.Contrato, e.Documento)).Where(g => g.Count() == 1)
            .ToDictionary(g => g.Key, g => g.Single());
    }

    internal static async Task<PlanificadorValidacionInbound> PrepararAsync(SimulacionPlazosValidacionInbound regla,
        DateTime corte, IPendientesValidacionInboundQueryContext? indice, IReadOnlyCollection<Guid> contratos, CancellationToken ct)
    {
        regla.Comprobar();
        List<EntradaIndice> entradas = [];
        if (regla.Desde == InicioPlazoValidacionInbound.Indexacion && indice is not null)
        {
            entradas = await indice.PendientesValidacionInbound.AsNoTracking()
                .Where(p => contratos.Contains(p.ContratoAccesoId) && p.IndexadoEnUtc <= corte
                    && p.Estado == EstadoPendienteValidacionInbound.PendienteDeVeredicto)
                .Select(p => new EntradaIndice(p.ContratoAccesoId, p.DocumentoOrigenId, p.TrabajadorOrigenId,
                    p.TipoDocumentoId, p.SubidoEnUtc, p.IndexadoEnUtc))
                .ToListAsync(ct);
        }
        return new(regla, corte, entradas);
    }

    private PreviaPlazoValidacionInbound Calcular(DocumentoPendienteInboundDto fila)
    {
        var clave = new SubidaParaPriorizarInbound(fila.ContratoAccesoId, fila.DocumentoOrigenId, fila.SubidoUtc);
        var urgente = _urgencias.Contains(clave);
        DateTime? inicio = null;
        // La subida original y la indexación preceden a la reapertura. Ninguna inicia el plazo de revalidación.
        if (fila.Revalidaciones.Count == 0 && fila.SubidoUtc.Kind == DateTimeKind.Utc && fila.SubidoUtc.Ticks > 0 && fila.SubidoUtc <= _corte)
        {
            if (_regla.Desde == InicioPlazoValidacionInbound.SubidaOriginal)
                inicio = fila.SubidoUtc;
            else if (_entradas.TryGetValue((fila.ContratoAccesoId, fila.DocumentoOrigenId), out var e)
                && e.Trabajador == fila.TrabajadorId && e.Tipo == fila.TipoDocumentoId && e.Subida == fila.SubidoUtc
                && e.Indexada >= fila.SubidoUtc && e.Indexada.Kind == DateTimeKind.Utc)
                inicio = e.Indexada;
        }

        var plazo = urgente ? _regla.Urgente : _regla.Ordinario;
        DateTime? limite = inicio is { } desde && plazo.Ticks <= DateTime.MaxValue.Ticks - desde.Ticks
            ? desde.Add(plazo) : null;
        return new(urgente, _regla.Desde, inicio, limite, limite is null ? null : limite <= _corte, fila.SubidoPorQuienValida);
    }

    internal IReadOnlyList<DocumentoPendienteInboundDto> Ordenar(IEnumerable<DocumentoPendienteInboundDto> cola) =>
        cola.Select(f => f with { PreviaPlazo = Calcular(f) })
            .OrderByDescending(f => f.PreviaPlazo!.Urgente)
            .ThenBy(f => f.PreviaPlazo!.LimiteUtc ?? DateTime.MaxValue)
            .ThenBy(f => f.ContratoAccesoId).ThenBy(f => f.DocumentoOrigenId).ToArray();
}
