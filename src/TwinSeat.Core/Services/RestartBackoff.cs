namespace TwinSeat.Core.Services;

/// <summary>
/// Deterministic restart backoff tracker for Child Session / Sunshine watchdog recovery.
/// </summary>
public sealed class RestartBackoff(int maxRetries = 3, int baseDelaySeconds = 3)
{
    private int _attempts;

    public int Attempts => _attempts;
    public int MaxRetries => maxRetries;
    public bool CanRetry => _attempts < maxRetries;

    public TimeSpan? NextDelay()
    {
        if (_attempts >= maxRetries)
            return null;

        var multiplier = 1 << _attempts; // 1, 2, 4...
        _attempts++;
        return TimeSpan.FromSeconds(baseDelaySeconds * multiplier);
    }

    public void Reset() => _attempts = 0;
}

/// <summary>
/// Calculates Windows RDP/Child Session <c>DWMFRAMEINTERVAL</c> values in milliseconds.
/// </summary>
public static class DwmFrameIntervalCalculator
{
    public const int DefaultWindowsFrameIntervalMs = 33; // ~30 FPS default

    public static int CalculateMs(int targetFps)
    {
        var clamped = Math.Clamp(targetFps, 30, 120);
        // 60 FPS -> 15ms (~66Hz headroom), 120 FPS -> 8ms
        return Math.Max(8, (int)Math.Floor(1000.0 / clamped) - (clamped == 60 ? 1 : 0));
    }
}
