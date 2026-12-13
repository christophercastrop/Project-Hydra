using FluentAssertions;

namespace CaeManager.Web.Tests;

internal sealed class RelojRefrescoManual : TimeProvider, ITimer
{
    private Action? _minuto;
    public bool Liberado { get; private set; }

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        if (period != TimeSpan.FromMinutes(1)) return base.CreateTimer(callback, state, dueTime, period);
        dueTime.Should().Be(period);
        (_minuto is null).Should().BeTrue("solo debe haber un temporizador de refresco");
        _minuto = () => callback(state);
        return this;
    }

    public void Minuto() => _minuto!();
    public bool Change(TimeSpan dueTime, TimeSpan period) => false;
    public void Dispose() => Liberado = true;
    public ValueTask DisposeAsync() { Dispose(); return ValueTask.CompletedTask; }
}
