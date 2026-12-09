namespace Rdc.Agent.Core;

/// <summary>Heartbeat timing (A3): interval ± jitter, clamped 5–15 min; exponential back-off with a cap while offline.</summary>
public static class Schedule
{
    public static readonly TimeSpan MinInterval = TimeSpan.FromMinutes(5);
    public static readonly TimeSpan MaxInterval = TimeSpan.FromMinutes(15);
    public static readonly TimeSpan BackoffBase = TimeSpan.FromSeconds(30);

    /// <param name="sample">Uniform in [0, 1).</param>
    public static TimeSpan NextHeartbeat(int intervalSeconds, int jitterPercent, double sample)
    {
        var interval = Math.Clamp(intervalSeconds, (int)MinInterval.TotalSeconds, (int)MaxInterval.TotalSeconds);
        var jitter = Math.Clamp(jitterPercent, 0, 50) / 100.0;
        return TimeSpan.FromSeconds(interval * (1 + jitter * (2 * sample - 1)));
    }

    /// <summary>Full-jitter exponential back-off: 30 s, 60 s, 120 s … capped at the heartbeat interval ceiling.</summary>
    public static TimeSpan Backoff(int failures, double sample)
    {
        var ceiling = Math.Min(BackoffBase.TotalSeconds * Math.Pow(2, Math.Clamp(failures - 1, 0, 10)), MaxInterval.TotalSeconds);
        return TimeSpan.FromSeconds(Math.Max(5, ceiling * sample));
    }
}
