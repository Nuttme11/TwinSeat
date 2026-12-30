using TwinSeat.Core.Common;
using TwinSeat.Core.Models;

namespace TwinSeat.Core.Abstractions;

/// <summary>
/// Manages the native Windows Child Session lifecycle (Seat 2).
/// </summary>
public interface ISessionManager
{
    bool IsChildSessionsSupported();
    bool IsChildSessionsEnabled();
    Result EnsureChildSessionsEnabled();
    int? FindActiveChildSessionId();
    Task<Result> StartOrAttachSeat2Async(CancellationToken ct = default);
    Task<Result> StopSeat2Async(CancellationToken ct = default);
}

/// <summary>
/// Manages the isolated portable Sunshine instance bound to Seat 2.
/// </summary>
public interface IStreamingHostManager
{
    bool IsRunning { get; }
    Task<Result<string>> EnsureConfigAsync(AppConfig config, StreamingPortBlock ports, string? bindIp, CancellationToken ct = default);
    Task<Result> StartAsync(AppConfig config, StreamingPortBlock ports, string? bindIp, CancellationToken ct = default);
    Task StopAsync(CancellationToken ct = default);
}

/// <summary>
/// Extensible boundary for isolating applications inside Seat 2.
/// MVP uses <c>CliProfileIsolationProvider</c>; future Sandboxie-Plus plugs in here.
/// </summary>
public interface IAppIsolationProvider
{
    string ProviderName { get; }
    bool Supports(AppIsolationMode mode);
    string BuildArguments(AppProfileSpec profile, string profileRootDir);
    Result Launch(AppProfileSpec profile, string profileRootDir);
}

/// <summary>
/// Provides GPU/VRAM/NVENC telemetry for the UI and tray alerts.
/// </summary>
public interface ITelemetryProvider
{
    Task<GpuTelemetrySnapshot> ReadGpuAsync(CancellationToken ct = default);
}

/// <summary>
/// Safely applies and rolls back Windows DWM frame interval tweaks.
/// </summary>
public interface IRegistryTweakService
{
    bool HasBackup();
    Result ApplyDwmFrameIntervalForFps(int targetFps);
    Result RestoreDwmFrameInterval();
}

/// <summary>
/// Resolves local network details and allocates conflict-free streaming port blocks.
/// </summary>
public interface INetworkInspector
{
    string? DetectTailscaleIpv4();
    bool IsPortAvailable(int port);
}
