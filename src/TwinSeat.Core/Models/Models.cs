namespace TwinSeat.Core.Models;

/// <summary>
/// Persistent root configuration stored in %LOCALAPPDATA%\TwinSeat\config.json.
/// Never stores passwords or tokens.
/// </summary>
public sealed record AppConfig
{
    public int SchemaVersion { get; init; } = 2;
    public int BasePort { get; init; } = 48989;
    public bool LockPort { get; init; } = false;
    public bool AutoOpenPinUi { get; init; } = false;
    public int TargetFps { get; init; } = 60;
    public int TargetWidth { get; init; } = 1920;
    public int TargetHeight { get; init; } = 1080;
    public bool AutostartEnabled { get; init; } = true;
    public bool ApplyDwm60FpsTweak { get; init; } = true;
    public bool DisableSecureDesktopPrompt { get; init; } = true;
    public bool KeepDisplayAwake { get; init; } = true;
    public bool GuardSteamPid { get; init; } = true;
    public bool AutoStartSeat2OnLaunch { get; init; } = true;
    public bool AutoConfigureFirewall { get; init; } = true;
    public StreamingBackendMode BackendMode { get; init; } = StreamingBackendMode.SunshinePortable;
    public string CustomBackendExePath { get; init; } = "";
    public string PreferredAudioSink { get; init; } = "";
    public string SunshineDirectory { get; init; } = "";
    public string GitHubRepo { get; init; } = "Nuttme11/TwinSeat";
    public bool AutoCheckUpdates { get; init; } = true;
    public bool WizardCompleted { get; init; } = false;
    public ThemeConfig Theme { get; init; } = new();
    public List<AppProfileSpec> Profiles { get; init; } = DefaultProfiles();

    public static List<AppProfileSpec> DefaultProfiles() =>
    [
        new("chrome", "Google Chrome", AppIsolationMode.CliProfile, "chrome.exe", "--user-data-dir=\"{profileDir}\""),
        new("edge", "Microsoft Edge", AppIsolationMode.CliProfile, "msedge.exe", "--user-data-dir=\"{profileDir}\""),
        new("firefox", "Mozilla Firefox", AppIsolationMode.CliProfile, "firefox.exe", "-P TwinSeat -no-remote"),
        new("steam", "Steam (Seat 2)", AppIsolationMode.CliProfile, "steam.exe", "-master_ipc_name_override=TwinSeat2"),
        new("discord", "Discord", AppIsolationMode.CliProfile, "Discord.exe", "--processStart Discord.exe"),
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
    public bool Frame { get; init; } = false;
    public bool Globe { get; init; } = true;
    public bool Grid { get; init; } = true;
    public bool Scan { get; init; } = true;
    public bool Anim { get; init; } = true;
}

public enum StreamingBackendMode
{
    SunshinePortable = 0,
    ExistingApollo = 1,
    CustomExe = 2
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
/// Shared folder availability for the Profiles tab.
/// </summary>
public sealed record SharedFolderInfo(
    string Id,
    string Label,
    string Path,
    bool Exists);

/// <summary>
/// Resolved runtime view of an app profile including detected executable path.
/// </summary>
public sealed record ProfileRuntimeInfo(
    string Id,
    string DisplayName,
    AppIsolationMode Mode,
    string ExecutableName,
    string? ResolvedPath,
    bool IsInstalled,
    string ArgumentsPreview);

/// <summary>
/// Candidate port block displayed in the Port Picker modal.
/// </summary>
public sealed record PortCandidateInfo(
    int BasePort,
    int HttpsPort,
    int WebUiPort,
    int RtspPort,
    bool IsAllFree,
    int BusyCount,
    bool IsCurrent,
    bool OverlapsApollo);

/// <summary>
/// Detailed live status of a single TCP/UDP port for the Port Cleaner modal.
/// </summary>
public sealed record PortEntryStatus(
    int Port,
    string Protocol,
    string Purpose,
    string Category,
    bool IsBusy,
    int? Pid,
    string? ProcessName,
    bool IsSafeToKill,
    bool IsProtected);

/// <summary>
/// Descriptor pairing a port number/protocol with a human-readable purpose description.
/// </summary>
public sealed record PortPurposeDescriptor(
    int Port,
    string Protocol,
    string Purpose,
    string Category);

/// <summary>
/// Snapshot of Seat 1 / Seat 2 runtime state pushed to the UI and tray.
/// All hardware, network, audio, and port values are dynamically detected from the host machine.
/// </summary>
public sealed record RuntimeStatusSnapshot(
    string AppVersion,
    string OsDescription,
    string CpuName,
    double TotalRamGb,
    string DefaultAudioDevice,
    bool IsElevated,
    bool IsWindows11ProSupported,
    bool IsChildSessionEnabled,
    int? ChildSessionId,
    bool IsSeat2Running,
    bool IsSeat1AudioMuted,
    bool IsSunshineInstalled,
    string SunshinePath,
    StreamingBackendMode BackendMode,
    string? DetectedApolloExePath,
    string? ActiveBackendExePath,
    bool IsSunshineRunning,
    bool IsWebUiReachable,
    bool IsApolloDetected,
    int? PrimaryHostPort,
    bool IsPipeConnected,
    bool IsFirewallConfigured,
    string? TailscaleIp,
    string? LocalLanIp,
    int ActiveBasePort,
    bool LockPort,
    bool AutoOpenPinUi,
    int HttpsPort,
    int WebUiPort,
    int RtspPort,
    int VideoUdpPort,
    int ControlUdpPort,
    int AudioUdpPort,
    int TargetFps,
    bool HasDwmBackup,
    int? DwmIntervalMs,
    bool HasSecureDesktopBackup,
    bool IsKeepAwakeActive,
    bool IsSteamPidGuardActive,
    string PreferredAudioSink,
    IReadOnlyList<string> PlaybackDevices,
    GpuTelemetrySnapshot Gpu,
    string? LatestAvailableVersion,
    string? LastError,
    IReadOnlyList<SharedFolderInfo> SharedFolders,
    IReadOnlyList<ProfileRuntimeInfo> Profiles,
    IReadOnlyList<string> RecentLogs);

/// <summary>
/// Backup of the original DWMFRAMEINTERVAL registry value for safe 1-click rollback.
/// </summary>
public sealed record DwmBackupRecord(
    bool ExistedBefore,
    int? OriginalValue,
    DateTimeOffset SavedAtUtc);
