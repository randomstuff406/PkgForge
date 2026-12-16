namespace PkgForge.Core;

/// <summary>Progress of a long-running operation. <see cref="Done"/>/<see cref="Total"/> are bytes unless stated.</summary>
public readonly record struct JobProgress(string Stage, string? Item, long Done, long Total, int ItemsDone, int ItemsTotal)
{
    public double Fraction => Total > 0 ? Math.Clamp((double)Done / Total, 0, 1) : 0;
    public static JobProgress Message(string stage) => new(stage, null, 0, 0, 0, 0);
}

/// <summary>Reports progress at most every ~80 ms from any thread, plus always the final state.</summary>
internal sealed class ThrottledProgress
{
    private readonly IProgress<JobProgress>? _target;
    private long _last;
    private const long IntervalTicks = TimeSpan.TicksPerMillisecond * 80;

    public ThrottledProgress(IProgress<JobProgress>? target) => _target = target;

    public void Report(Func<JobProgress> make, bool force = false)
    {
        if (_target == null) return;
        long now = DateTime.UtcNow.Ticks;
        long last = Interlocked.Read(ref _last);
        if (!force && now - last < IntervalTicks) return;
        if (!force && Interlocked.CompareExchange(ref _last, now, last) != last) return;
        if (force) Interlocked.Exchange(ref _last, now);
        _target.Report(make());
    }
}
