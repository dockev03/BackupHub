namespace BackupHub.Agent.Connection;

/// <summary>
/// Delay before the next connection attempt (PROTOCOL.md, "Timeouts et limites"): exponential from 1 s to 60 s, each
/// delay multiplied by a random factor between 0.8 and 1.2 so that agents cut off together do not come back together.
/// Not thread-safe: owned by the connection loop.
/// </summary>
public sealed class ReconnectBackoff(Func<double> nextUnitInterval)
{
    public static readonly TimeSpan Initial = TimeSpan.FromSeconds(1);

    public static readonly TimeSpan Maximum = TimeSpan.FromSeconds(60);

    /// <summary>Relative amplitude of the jitter (±20 %).</summary>
    public const double Jitter = 0.2;

    private TimeSpan _next = Initial;

    public ReconnectBackoff()
        : this(Random.Shared.NextDouble)
    {
    }

    /// <summary>The delay before the next attempt; the following one doubles, up to <see cref="Maximum"/>.</summary>
    public TimeSpan NextDelay()
    {
        var delay = _next;
        _next = delay >= Maximum / 2 ? Maximum : delay * 2;
        return WithJitter(delay);
    }

    /// <summary>The maximum delay at once, for a refusal that retrying soon cannot fix (incompatible version).</summary>
    public TimeSpan NextMaximumDelay()
    {
        _next = Maximum;
        return WithJitter(Maximum);
    }

    /// <summary>After a successful connection: the next failure waits <see cref="Initial"/> again.</summary>
    public void Reset() => _next = Initial;

    private TimeSpan WithJitter(TimeSpan delay)
    {
        var unit = Math.Clamp(nextUnitInterval(), 0.0, 1.0);
        return delay * (1.0 + (Jitter * ((2.0 * unit) - 1.0)));
    }
}
