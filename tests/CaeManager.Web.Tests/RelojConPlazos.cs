namespace CaeManager.Web.Tests;

/// <summary>Reloj que solo corre con <see cref="Avanzar"/>, que dispara en orden los plazos que vencen.</summary>
internal sealed class RelojConPlazos : TimeProvider
{
    private readonly List<Plazo> _plazos = [];
    private DateTimeOffset _ahora = DateTimeOffset.UtcNow;

    public override DateTimeOffset GetUtcNow() => _ahora;

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        var plazo = new Plazo(this, () => callback(state));
        plazo.Change(dueTime, period);
        _plazos.Add(plazo);
        return plazo;
    }

    public void Avanzar(TimeSpan tiempo)
    {
        _ahora += tiempo;
        foreach (var plazo in _plazos.Where(p => p.Vence <= _ahora).OrderBy(p => p.Vence).ToList())
        {
            _plazos.Remove(plazo);
            plazo.AlVencer();
        }
    }

    private sealed class Plazo(RelojConPlazos reloj, Action alVencer) : ITimer
    {
        public DateTimeOffset Vence { get; private set; }
        public Action AlVencer { get; } = alVencer;

        public bool Change(TimeSpan dueTime, TimeSpan period)
        {
            Vence = dueTime == Timeout.InfiniteTimeSpan ? DateTimeOffset.MaxValue : reloj._ahora + dueTime;
            return true;
        }

        public void Dispose() => reloj._plazos.Remove(this);

        public ValueTask DisposeAsync()
        {
            Dispose();
            return ValueTask.CompletedTask;
        }
    }
}
