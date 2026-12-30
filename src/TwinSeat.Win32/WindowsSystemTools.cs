using System.Diagnostics;
using System.Security.Principal;
using Microsoft.Win32;
using TwinSeat.Core.Common;
using TwinSeat.Core.Models;

namespace TwinSeat.Win32;

/// <summary>
/// Real Windows administration helpers: elevation check, Apollo detection, LAN+Tailscale Firewall rules,
/// elevated Task Scheduler autostart, and DWM registry inspection.
/// </summary>
public static class WindowsSystemTools
{
    private const string FirewallRuleTcp = "TwinSeat Seat2 TCP (LAN+Tailscale)";
    private const string FirewallRuleUdp = "TwinSeat Seat2 UDP (LAN+Tailscale)";
    private const string ScheduledTaskName = "TwinSeat-Host";

    public static bool IsElevated()
    {
        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
        }
        catch
        {
            return false;
        }
    }

    public static bool RestartAsAdministrator(string exePath, string args = "--host")
    {
        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = exePath,
                Arguments = args,
                UseShellExecute = true,
                Verb = "runas"
            });
            return true;
        }
        catch
        {
            return false;
        }
    }

    public static bool IsApolloOrMainSunshineDetected(INetworkProbe probe) =>
        DetectPrimaryHostPort(probe).HasValue;

    public static int? DetectPrimaryHostPort(INetworkProbe probe)
    {
        if (!probe.IsTcpPortFree(47989) || Process.GetProcessesByName("apollo").Length > 0)
            return 47989;
        return null;
    }

    public static (string CpuName, double TotalRamGb, string AudioDevice) DetectHostSpecs()
    {
        var cpu = "CPU";
        double ramGb = 0;
        var audio = "Default Audio Device";

        try
        {
            using var p = Process.Start(new ProcessStartInfo
            {
                FileName = "powershell.exe",
                Arguments = "-NoProfile -NonInteractive -Command \"$c=(Get-CimInstance Win32_Processor | Select-Object -First 1).Name; $r=(Get-CimInstance Win32_ComputerSystem).TotalPhysicalMemory; $a=(Get-CimInstance Win32_SoundDevice | Where-Object {$_.Status -eq 'OK'} | Select-Object -First 1).Name; Write-Output ($c + '|' + $r + '|' + $a)\"",
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            });
            if (p is not null)
            {
                var line = p.StandardOutput.ReadToEnd().Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
                p.WaitForExit(5000);
                if (!string.IsNullOrWhiteSpace(line))
                {
                    var parts = line.Split('|');
                    if (parts.Length >= 1 && !string.IsNullOrWhiteSpace(parts[0])) cpu = parts[0].Trim();
                    if (parts.Length >= 2 && double.TryParse(parts[1].Trim(), System.Globalization.CultureInfo.InvariantCulture, out var bytes))
                        ramGb = Math.Round(bytes / (1024.0 * 1024.0 * 1024.0), 1);
                    if (parts.Length >= 3 && !string.IsNullOrWhiteSpace(parts[2])) audio = parts[2].Trim();
                }
            }
        }
        catch { }

        return (cpu, ramGb, audio);
    }

    public static bool IsFirewallConfigured()
    {
        try
        {
            using var p = Process.Start(new ProcessStartInfo
            {
                FileName = "netsh",
                Arguments = $"advfirewall firewall show rule name=\"{FirewallRuleTcp}\"",
                RedirectStandardOutput = true,
                UseShellExecute = false,
                CreateNoWindow = true
            });
            if (p is null) return false;
            var outText = p.StandardOutput.ReadToEnd();
            p.WaitForExit(4000);
            return p.ExitCode == 0 && outText.Contains(FirewallRuleTcp, StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    public static Result ConfigureFirewallRules(StreamingPortBlock ports)
    {
        if (!IsElevated())
            return Result.Failure("Administrator privileges required to configure Windows Firewall.", "ADMIN_REQUIRED");

        try
        {
            var tcpList = string.Join(",", ports.AllTcpPorts);
            var udpList = string.Join(",", ports.AllUdpPorts);
            var scope = "LocalSubnet,100.64.0.0/10"; // Strictly LAN + Tailscale CGNAT

            RunNetsh($"advfirewall firewall delete rule name=\"{FirewallRuleTcp}\"");
            RunNetsh($"advfirewall firewall delete rule name=\"{FirewallRuleUdp}\"");

            var tcpCode = RunNetsh($"advfirewall firewall add rule name=\"{FirewallRuleTcp}\" dir=in action=allow protocol=TCP localport={tcpList} remoteip={scope} profile=private,domain");
            var udpCode = RunNetsh($"advfirewall firewall add rule name=\"{FirewallRuleUdp}\" dir=in action=allow protocol=UDP localport={udpList} remoteip={scope} profile=private,domain");

            return tcpCode == 0 && udpCode == 0
                ? Result.Success()
                : Result.Failure("netsh failed to register one or more firewall rules.", "FIREWALL_ADD_FAILED");
        }
        catch (Exception ex)
        {
            return Result.Failure($"Firewall configuration failed: {ex.Message}", "FIREWALL_ERROR");
        }
    }

    public static Result SetElevatedAutostart(bool enabled, string exePath)
    {
        try
        {
            if (IsElevated())
            {
                if (enabled)
                {
                    var code = RunProcess("schtasks.exe", $"/Create /F /TN \"{ScheduledTaskName}\" /SC ONLOGON /RL HIGHEST /TR \"\\\"{exePath}\\\" --host --minimized\"");
                    if (code == 0)
                    {
                        AutostartHelper.SetEnabled(false, exePath); // avoid duplicate startup entry
                        return Result.Success();
                    }
                }
                else
                {
                    RunProcess("schtasks.exe", $"/Delete /F /TN \"{ScheduledTaskName}\"");
                }
            }

            AutostartHelper.SetEnabled(enabled, exePath);
            return Result.Success();
        }
        catch (Exception ex)
        {
            return Result.Failure($"Autostart update failed: {ex.Message}", "AUTOSTART_ERROR");
        }
    }

    public static int? ReadCurrentDwmIntervalMs()
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\Terminal Server\WinStations", writable: false);
            return key?.GetValue("DWMFRAMEINTERVAL") is int val ? val : null;
        }
        catch
        {
            return null;
        }
    }

    public static Result OpenUrl(string url)
    {
        try
        {
            Process.Start(new ProcessStartInfo { FileName = url, UseShellExecute = true });
            return Result.Success();
        }
        catch (Exception ex)
        {
            return Result.Failure($"Не удалось открыть {url}: {ex.Message}", "OPEN_URL_FAILED");
        }
    }

    public static void OpenFolder(string path)
    {
        try
        {
            Directory.CreateDirectory(path);
            Process.Start(new ProcessStartInfo { FileName = "explorer.exe", Arguments = $"\"{path}\"", UseShellExecute = true });
        }
        catch { }
    }

    private static int RunNetsh(string args) => RunProcess("netsh.exe", args);

    private static int RunProcess(string fileName, string args)
    {
        using var p = Process.Start(new ProcessStartInfo
        {
            FileName = fileName,
            Arguments = args,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        });
        if (p is null) return -1;
        p.WaitForExit(8000);
        return p.ExitCode;
    }

    public interface INetworkProbe
    {
        bool IsTcpPortFree(int port);
    }
}
