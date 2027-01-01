using System.Diagnostics;
using Microsoft.Win32;

namespace TwinSeat.Win32;

/// <summary>
/// Protects Seat 1's running Steam client from being killed when a second Steam instance starts inside Seat 2.
/// Per <c>cziberpv/second-seat/FINDINGS.md</c> (MIT License), Steam writes its PID globally to
/// <c>HKLM\SOFTWARE\Valve\Steam\SteamPID</c> (and <c>WOW6432Node</c>).
/// This guard snapshots Seat 1's live Steam PID and restores it if another Steam overwrites it.
/// </summary>
public sealed class SteamPidGuard
{
    private static readonly string[] SteamKeyPaths =
    [
        @"SOFTWARE\Valve\Steam",
        @"SOFTWARE\WOW6432Node\Valve\Steam"
    ];

    private int? _protectedSeat1Pid;
    public bool IsProtecting => _protectedSeat1Pid.HasValue && IsProcessAlive(_protectedSeat1Pid.Value);

    public void CaptureOrRestore()
    {
        // Only touch registry if we have admin rights (otherwise silently skip)
        if (!WindowsSystemTools.IsElevated())
            return;

        try
        {
            if (_protectedSeat1Pid.HasValue && !IsProcessAlive(_protectedSeat1Pid.Value))
                _protectedSeat1Pid = null;

            // Find Seat 1's console steam.exe PID if not captured yet
            if (!_protectedSeat1Pid.HasValue)
            {
                var mySession = Process.GetCurrentProcess().SessionId;
                foreach (var p in Process.GetProcessesByName("steam"))
                {
                    using (p)
                    {
                        if (p.SessionId == mySession)
                        {
                            _protectedSeat1Pid = p.Id;
                            break;
                        }
                    }
                }
            }

            if (!_protectedSeat1Pid.HasValue)
                return;

            var targetPid = _protectedSeat1Pid.Value;
            foreach (var subPath in SteamKeyPaths)
            {
                try
                {
                    using var key = Registry.LocalMachine.OpenSubKey(subPath, writable: true);
                    if (key is null) continue;
                    var current = key.GetValue("SteamPID");
                    if (current is int curPid && curPid != targetPid)
                        key.SetValue("SteamPID", targetPid, RegistryValueKind.DWord);
                }
                catch { }
            }
        }
        catch { }
    }

    public void Reset() => _protectedSeat1Pid = null;

    private static bool IsProcessAlive(int pid)
    {
        try
        {
            using var p = Process.GetProcessById(pid);
            return !p.HasExited;
        }
        catch
        {
            return false;
        }
    }
}
