using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32;
using TwinSeat.Core.Abstractions;
using TwinSeat.Core.Common;

namespace TwinSeat.Win32;

/// <summary>
/// Manages native Windows 11 Pro Child Sessions via documented <c>wtsapi32.dll</c> APIs.
/// Zero <c>termsrv.dll</c> patching, zero virtualization.
/// </summary>
public sealed partial class WindowsChildSessionManager : ISessionManager
{
    private const uint WtsCurrentSession = unchecked((uint)-1);
    private Process? _rdpHostProcess;

    [LibraryImport("wtsapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool WTSEnableChildSessions([MarshalAs(UnmanagedType.Bool)] bool bEnable);

    [LibraryImport("wtsapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool WTSIsChildSessionsEnabled([MarshalAs(UnmanagedType.Bool)] out bool pbEnabled);

    [LibraryImport("wtsapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool WTSGetChildSessionId(out uint pSessionId);

    [LibraryImport("wtsapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool WTSLogoffSession(IntPtr hServer, uint sessionId, [MarshalAs(UnmanagedType.Bool)] bool bWait);

    public bool IsChildSessionsSupported()
    {
        try
        {
            if (Environment.OSVersion.Version.Build < 22000)
                return false; // Target is Windows 11 Pro+

            using var key = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion");
            var edition = key?.GetValue("EditionID")?.ToString() ?? string.Empty;
            return !edition.Contains("Core", StringComparison.OrdinalIgnoreCase); // Home editions lack Child Sessions
        }
        catch
        {
            return false;
        }
    }

    public bool IsChildSessionsEnabled()
    {
        try
        {
            return WTSIsChildSessionsEnabled(out var enabled) && enabled;
        }
        catch
        {
            return false;
        }
    }

    public Result EnsureChildSessionsEnabled()
    {
        if (!IsChildSessionsSupported())
            return Result.Failure("Native Child Sessions require Windows 11 Pro/Enterprise/Education.", "OS_UNSUPPORTED");

        try
        {
            if (IsChildSessionsEnabled())
                return Result.Success();

            var ok = WTSEnableChildSessions(true);
            return ok
                ? Result.Success()
                : Result.Failure($"WTSEnableChildSessions failed (Win32 error {Marshal.GetLastWin32Error()}). Run as Administrator once.", "WTS_ENABLE_FAILED");
        }
        catch (Exception ex)
        {
            return Result.Failure($"Child Session check failed: {ex.Message}", "WTS_ERROR");
        }
    }

    public int? FindActiveChildSessionId()
    {
        try
        {
            if (WTSGetChildSessionId(out var sessionId) && sessionId != 0 && sessionId != WtsCurrentSession)
                return (int)sessionId;
        }
        catch
        {
            // Not supported or no active child session
        }

        return null;
    }

    public Task<Result> StartOrAttachSeat2Async(CancellationToken ct = default)
    {
        var enabled = EnsureChildSessionsEnabled();
        if (!enabled.IsSuccess)
            return Task.FromResult(enabled);

        if (FindActiveChildSessionId().HasValue)
            return Task.FromResult(Result.Success());

        try
        {
            // Stage an RDP profile targeting loopback child session; keep window non-minimized so DWM stays active.
            var rdpDir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "TwinSeat");
            Directory.CreateDirectory(rdpDir);
            var rdpPath = Path.Combine(rdpDir, "seat2-child.rdp");

            var rdpContent = """
                full address:s:localhost
                connect to console:i:0
                enablecredsspsupport:i:1
                audiomode:i:0
                audiocapturemode:i:1
                redirectprinters:i:0
                redirectcomports:i:0
                redirectsmartcards:i:0
                redirectclipboard:i:1
                displayconnectionbar:i:0
                desktopwidth:i:1920
                desktopheight:i:1080
                session bpp:i:32
                compression:i:0
                """;
            File.WriteAllText(rdpPath, rdpContent);

            _rdpHostProcess = Process.Start(new ProcessStartInfo
            {
                FileName = "mstsc.exe",
                Arguments = $"\"{rdpPath}\"",
                UseShellExecute = true
            });

            return Task.FromResult(_rdpHostProcess is null
                ? Result.Failure("Failed to start loopback RDP child session.", "RDP_START_FAILED")
                : Result.Success());
        }
        catch (Exception ex)
        {
            return Task.FromResult(Result.Failure($"Failed to launch Child Session: {ex.Message}", "CHILD_START_ERROR"));
        }
    }

    public Task<Result> StopSeat2Async(CancellationToken ct = default)
    {
        try
        {
            var id = FindActiveChildSessionId();
            if (id.HasValue)
                WTSLogoffSession(IntPtr.Zero, (uint)id.Value, false);

            if (_rdpHostProcess is { HasExited: false })
                _rdpHostProcess.Kill(entireProcessTree: true);
        }
        catch
        {
            // Best-effort cleanup
        }
        finally
        {
            _rdpHostProcess?.Dispose();
            _rdpHostProcess = null;
        }

        return Task.FromResult(Result.Success());
    }

    public static string GetWindowsEditionSummary()
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion");
            var product = key?.GetValue("ProductName")?.ToString() ?? "Windows";
            var build = Environment.OSVersion.Version.Build;
            if (build >= 22000 && product.Contains("Windows 10", StringComparison.OrdinalIgnoreCase))
                product = product.Replace("Windows 10", "Windows 11", StringComparison.OrdinalIgnoreCase);
            return $"{product} (Build {build})";
        }
        catch
        {
            return Environment.OSVersion.VersionString;
        }
    }
}
