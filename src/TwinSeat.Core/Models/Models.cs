namespace TwinSeat.Core.Models;

/// <summary>
/// Persistent root configuration stored in %LOCALAPPDATA%\TwinSeat\config.json.
/// Never stores passwords or tokens.
/// </summary>
public sealed record AppConfig
{
    public int SchemaVersion { get; init; } = 1;
    public int BasePort { get; init; } = 48989;
    public int TargetFps { get; init; } = 60;
    public int TargetWidth { get; init; } = 1920;
    public int TargetHeight { get; init; } = 1080;
    public bool AutostartEnabled { get; init; } = true;
    public bool ApplyDwm60FpsTweak { get; init; } = true;
    public string PreferredAudioSink { get; init; } = "Remote Audio";
    public string SunshineDirectory { get; init; } = "";
    public string GitHubRepo { get; init; } = "Nuttme11/TwinSeat";
    public bool AutoCheckUpdates { get; init; } = true;
    public ThemeConfig Theme { get; init; } = new();
    public List<AppProfileSpec> Profiles { get; init; } = DefaultProfiles();

    public static List<AppProfileSpec> DefaultProfiles() =>
    [
        new("chrome", "Google Chrome", AppIsolationMode.CliProfile, "chrome.exe", "--user-data-dir=\"{profileDir}\""),
        new("firefox", "Mozilla Firefox", AppIsolationMode.CliProfile, "firefox.exe", "-P TwinSeat -no-remote"),
        new("steam", "Steam", AppIsolationMode.CliProfile, "steam.exe", "-offline"),
        new("discord", "Discord", AppIsolationMode.CliProfile, "Discord.exe", "--multi-instance"),
        new("anticheat", "Anticheat Games", AppIsolationMode.NativeDirect, "", "")
    ];
}

/// <summary>
/// Visual personalization settings synchronized with the pixel-brutalist WebView2 UI.
/// </summary>
public sealed record ThemeConfig
{
    public string Lang { get; init; } = "ru";
    public string Accent { get; init; } = "#b5ff7c";
    public int Dim { get; init; } = 12;
    public int Blur { get; init; } = 6;
    public int Opacity { get; init; } = 84;
    public int PixelSize { get; init; } = 6;
    public bool Frame { get; init; } = true;
    public bool Globe { get; init; } = true;
    public bool Grid { get; init; } = true;
    public bool Scan { get; init; } = true;
    public bool Anim { get; init; } = true;
}

public enum AppIsolationMode
{
    CliProfile = 0,
    NativeDirect = 1,
    SandboxieFuture = 2
}

/// <summary>
/// Specification for an app launched inside Seat 2 with optional profile isolation.
/// </summary>
public sealed record AppProfileSpec(
    string Id,
    string DisplayName,
    AppIsolationMode Mode,
    string ExecutableName,
    string ArgumentsTemplate,
    string? ExplicitExecutablePath = null);

/// <summary>
/// Complete port allocation block used by the isolated Sunshine (Seat 2) instance.
/// Offsets match Sunshine's port formula so there is zero collision with Apollo (:47989).
/// </summary>
public sealed record StreamingPortBlock(int BasePort)
{
    public int HttpsPort => BasePort - 5;       // 48984
    public int HttpPort => BasePort;            // 48989 (Moonlight discovery/connect)
    public int WebUiPort => BasePort + 1;       // 48990
    public int RtspPort => BasePort + 21;       // 49010
    public int VideoUdpPort => BasePort + 9;    // 48998
    public int ControlUdpPort => BasePort + 10; // 48999
    public int AudioUdpPort => BasePort + 11;   // 49000

    public IEnumerable<int> AllTcpPorts => [HttpsPort, HttpPort, WebUiPort, RtspPort];
    public IEnumerable<int> AllUdpPorts => [VideoUdpPort, ControlUdpPort, AudioUdpPort];
}

/// <summary>
/// Live host GPU & system telemetry snapshot.
/// </summary>
public sealed record GpuTelemetrySnapshot(
    string AdapterName,
    double VramUsedGb,
    double VramTotalGb,
    int GpuUtilizationPercent,
    int NvencActiveSessions,
    int NvencMaxSessions,
    bool IsIntegratedWarning)
{
    public double VramPercent => VramTotalGb > 0 ? Math.Clamp(VramUsedGb / VramTotalGb * 100.0, 0, 100) : 0;
    public bool IsVramHigh => VramPercent >= 85.0;
}

/// <summary>
/// Snapshot of Seat 1 / Seat 2 runtime state pushed to the UI and tray.
/// </summary>
public sealed record RuntimeStatusSnapshot(
    string AppVersion,
    string OsDescription,
    bool IsWindows11ProSupported,
    bool IsChildSessionEnabled,
    bool IsSeat2Running,
    bool IsSunshineRunning,
    bool IsPipeConnected,
    string? TailscaleIp,
    int ActiveBasePort,
    bool HasDwmBackup,
    GpuTelemetrySnapshot Gpu,
    string? LatestAvailableVersion,
    string? LastError);

/// <summary>
/// Backup of the original DWMFRAMEINTERVAL registry value for safe 1-click rollback.
/// </summary>
public sealed record DwmBackupRecord(
    bool ExistedBefore,
    int? OriginalValue,
    DateTimeOffset SavedAtUtc);
