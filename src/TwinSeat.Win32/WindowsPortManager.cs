using System.Diagnostics;
using TwinSeat.Core.Common;
using TwinSeat.Core.Models;
using TwinSeat.Core.Services;

namespace TwinSeat.Win32;

/// <summary>
/// Inspects which process owns each TCP/UDP port via <c>netstat -ano</c> and provides safe,
/// allowlist-guarded cleanup so the user can free stuck Seat 2 streaming ports without ever
/// killing critical Windows system processes or Seat 1's primary Apollo instance.
/// </summary>
public static class WindowsPortManager
{
    private static readonly HashSet<string> SafeStreamingNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "sunshine",
        "apollo",
        "twinseat"
    };

    private static readonly HashSet<string> ProtectedSystemNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "system",
        "idle",
        "svchost",
        "services",
        "lsass",
        "csrss",
        "wininit",
        "winlogon",
        "dwm",
        "explorer",
        "smss"
    };

    public static IReadOnlyList<PortEntryStatus> InspectPorts(StreamingPortBlock seat2Block, int? primaryHostPort)
    {
        var owners = ReadNetstatPortOwners();
        var descriptors = new List<PortPurposeDescriptor>(PortAllocator.DescribePortBlock(seat2Block, "SEAT_02"));

        if (primaryHostPort.HasValue && primaryHostPort.Value is >= 1024 and <= 65000)
        {
            var primaryBlock = new StreamingPortBlock(primaryHostPort.Value);
            descriptors.Add(new PortPurposeDescriptor(primaryBlock.HttpPort, "TCP", "Основной Apollo (Seat 1) — защищён от очистки", "SEAT_01"));
            descriptors.Add(new PortPurposeDescriptor(primaryBlock.WebUiPort, "TCP", "Web-UI основного Apollo (Seat 1) — защищён", "SEAT_01"));
        }

        var selfPid = Environment.ProcessId;
        var primaryProtectedPorts = primaryHostPort.HasValue
            ? new StreamingPortBlock(primaryHostPort.Value).AllTcpPorts
                .Concat(new StreamingPortBlock(primaryHostPort.Value).AllUdpPorts)
                .ToHashSet()
            : [];

        return descriptors.Select(d =>
        {
            var key = (d.Protocol, d.Port);
            if (!owners.TryGetValue(key, out var pid) || pid <= 0)
            {
                return new PortEntryStatus(
                    d.Port, d.Protocol, d.Purpose, d.Category,
                    IsBusy: false, Pid: null, ProcessName: null,
                    IsSafeToKill: false, IsProtected: d.Category == "SEAT_01");
            }

            var procName = TryGetProcessName(pid);
            var isPrimaryPort = primaryProtectedPorts.Contains(d.Port);
            var isSystem = procName is null || ProtectedSystemNames.Contains(procName);
            var isSelf = pid == selfPid;
            var isProtected = d.Category == "SEAT_01" || isPrimaryPort || isSystem || isSelf;
            var isStreaming = procName is not null && SafeStreamingNames.Contains(procName);

            return new PortEntryStatus(
                d.Port, d.Protocol, d.Purpose, d.Category,
                IsBusy: true, Pid: pid, ProcessName: procName ?? $"PID {pid}",
                IsSafeToKill: !isProtected && isStreaming,
                IsProtected: isProtected);
        }).ToList();
    }

    public static Result FreePort(int port, StreamingPortBlock seat2Block, int? primaryHostPort)
    {
        var entries = InspectPorts(seat2Block, primaryHostPort);
        var matches = entries.Where(e => e.Port == port && e.IsBusy && e.Pid.HasValue).ToList();

        // Also allow inspecting arbitrary port outside the current block
        if (matches.Count == 0)
        {
            var owners = ReadNetstatPortOwners();
            var any = owners.Where(kv => kv.Key.Port == port && kv.Value > 0).ToList();
            if (any.Count == 0)
                return Result.Success();

            var pid = any[0].Value;
            var procName = TryGetProcessName(pid);
            if (pid == Environment.ProcessId || procName is null || ProtectedSystemNames.Contains(procName))
                return Result.Failure($"Порт {port} занят защищённым процессом ({procName ?? $"PID {pid}"}) — завершать нельзя.", "PORT_PROTECTED");

            if (!SafeStreamingNames.Contains(procName))
                return Result.Failure($"Порт {port} занят посторонней программой ({procName}, PID {pid}). Закрой её вручную.", "PORT_FOREIGN_PROCESS");

            return KillPid(pid, procName, port);
        }

        var killed = 0;
        var lastError = "";
        foreach (var entry in matches.DistinctBy(m => m.Pid))
        {
            if (entry.IsProtected)
            {
                lastError = $"Порт {port} защищён ({entry.ProcessName}, PID {entry.Pid}).";
                continue;
            }
            if (!entry.IsSafeToKill)
            {
                lastError = $"Порт {port} занят {entry.ProcessName} (PID {entry.Pid}) — это не процесс Sunshine/Apollo/TwinSeat, закрой вручную.";
                continue;
            }
            var res = KillPid(entry.Pid!.Value, entry.ProcessName ?? "process", port);
            if (res.IsSuccess) killed++;
            else lastError = res.ErrorMessage ?? "";
        }

        return killed > 0
            ? Result.Success()
            : Result.Failure(string.IsNullOrWhiteSpace(lastError) ? $"Не удалось освободить порт {port}." : lastError, "PORT_CLEAR_FAILED");
    }

    public static Result<int> FreeSeat2Block(StreamingPortBlock seat2Block, int? primaryHostPort)
    {
        var entries = InspectPorts(seat2Block, primaryHostPort)
            .Where(e => e.Category == "SEAT_02" && e.IsBusy && e.IsSafeToKill && e.Pid.HasValue)
            .DistinctBy(e => e.Pid!.Value)
            .ToList();

        if (entries.Count == 0)
            return Result<int>.Success(0);

        var killed = 0;
        var errors = new List<string>();
        foreach (var entry in entries)
        {
            var res = KillPid(entry.Pid!.Value, entry.ProcessName ?? "process", entry.Port);
            if (res.IsSuccess) killed++;
            else if (!string.IsNullOrWhiteSpace(res.ErrorMessage)) errors.Add(res.ErrorMessage);
        }

        return killed > 0 || errors.Count == 0
            ? Result<int>.Success(killed)
            : Result<int>.Failure(string.Join(" | ", errors), "PORT_BLOCK_CLEAR_FAILED");
    }

    private static Result KillPid(int pid, string procName, int port)
    {
        try
        {
            using var proc = Process.GetProcessById(pid);
            proc.Kill(entireProcessTree: true);
            proc.WaitForExit(3000);
            return Result.Success();
        }
        catch (ArgumentException)
        {
            return Result.Success(); // already exited
        }
        catch (Exception ex)
        {
            return Result.Failure($"Не удалось завершить {procName} (PID {pid}) на порте {port}: {ex.Message} (попробуй [ADMIN]).", "KILL_FAILED");
        }
    }

    private static string? TryGetProcessName(int pid)
    {
        try
        {
            using var p = Process.GetProcessById(pid);
            return p.ProcessName;
        }
        catch
        {
            return null;
        }
    }

    private static Dictionary<(string Protocol, int Port), int> ReadNetstatPortOwners()
    {
        var map = new Dictionary<(string Protocol, int Port), int>();
        try
        {
            using var p = Process.Start(new ProcessStartInfo
            {
                FileName = "netstat.exe",
                Arguments = "-ano",
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            });
            if (p is null) return map;
            var output = p.StandardOutput.ReadToEnd();
            p.WaitForExit(5000);

            foreach (var raw in output.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
            {
                var line = raw.Trim();
                if (!line.StartsWith("TCP", StringComparison.OrdinalIgnoreCase) &&
                    !line.StartsWith("UDP", StringComparison.OrdinalIgnoreCase))
                    continue;

                var parts = line.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
                var proto = parts[0].ToUpperInvariant();
                if (proto == "TCP")
                {
                    if (parts.Length < 5 || !parts[3].Equals("LISTENING", StringComparison.OrdinalIgnoreCase))
                        continue;
                    if (!TryParseEndpointPort(parts[1], out var port) || !int.TryParse(parts[4], out var pid))
                        continue;
                    map.TryAdd(("TCP", port), pid);
                }
                else if (proto == "UDP")
                {
                    if (parts.Length < 4) continue;
                    if (!TryParseEndpointPort(parts[1], out var port) || !int.TryParse(parts[3], out var pid))
                        continue;
                    map.TryAdd(("UDP", port), pid);
                }
            }
        }
        catch { }
        return map;
    }

    private static bool TryParseEndpointPort(string endpoint, out int port)
    {
        port = 0;
        var idx = endpoint.LastIndexOf(':');
        if (idx < 0 || idx >= endpoint.Length - 1) return false;
        return int.TryParse(endpoint[(idx + 1)..], out port);
    }
}
