using System.Diagnostics;
using System.Globalization;
using TwinSeat.Core.Abstractions;
using TwinSeat.Core.Models;

namespace TwinSeat.Win32;

/// <summary>
/// Queries real GPU telemetry: prefers <c>nvidia-smi</c> on NVIDIA GPUs, and falls back to
/// Windows CIM (<c>Win32_VideoController</c>) for AMD / Intel / other adapters so the UI always shows
/// the user's actual hardware.
/// </summary>
public sealed class NvidiaTelemetryProvider : ITelemetryProvider
{
    private string? _cachedAdapterName;
    private double _cachedVramTotalGb;
    private bool _cachedIsIgpu;
    private bool _cimQueried;

    public async Task<GpuTelemetrySnapshot> ReadGpuAsync(CancellationToken ct = default)
    {
        var nv = await TryReadNvidiaSmiAsync(ct).ConfigureAwait(false);
        if (nv is not null)
            return nv;

        if (!_cimQueried)
        {
            _cimQueried = true;
            await QueryWindowsVideoControllerAsync(ct).ConfigureAwait(false);
        }

        return new GpuTelemetrySnapshot(
            AdapterName: _cachedAdapterName ?? "Windows Display Adapter",
            VramUsedGb: 0,
            VramTotalGb: _cachedVramTotalGb,
            GpuUtilizationPercent: 0,
            NvencActiveSessions: 0,
            NvencMaxSessions: 0,
            IsIntegratedWarning: _cachedIsIgpu);
    }

    private static async Task<GpuTelemetrySnapshot?> TryReadNvidiaSmiAsync(CancellationToken ct)
    {
        try
        {
            using var proc = Process.Start(new ProcessStartInfo
            {
                FileName = "nvidia-smi",
                Arguments = "--query-gpu=name,memory.used,memory.total,utilization.gpu --format=csv,noheader,nounits",
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            });
            if (proc is null) return null;

            var output = await proc.StandardOutput.ReadToEndAsync(ct).ConfigureAwait(false);
            await proc.WaitForExitAsync(ct).ConfigureAwait(false);
            if (proc.ExitCode != 0) return null;

            var line = output.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
            if (string.IsNullOrWhiteSpace(line)) return null;

            var parts = line.Split(',').Select(p => p.Trim()).ToArray();
            if (parts.Length < 4) return null;

            var name = parts[0];
            var usedMb = double.TryParse(parts[1], CultureInfo.InvariantCulture, out var u) ? u : 0;
            var totalMb = double.TryParse(parts[2], CultureInfo.InvariantCulture, out var tot) ? tot : 0;
            var util = int.TryParse(parts[3], CultureInfo.InvariantCulture, out var g) ? g : 0;
            var isIgpu = IsIntegratedName(name);

            return new GpuTelemetrySnapshot(
                AdapterName: name,
                VramUsedGb: Math.Round(usedMb / 1024.0, 1),
                VramTotalGb: Math.Round(totalMb / 1024.0, 1),
                GpuUtilizationPercent: util,
                NvencActiveSessions: 0,
                NvencMaxSessions: 2,
                IsIntegratedWarning: isIgpu);
        }
        catch
        {
            return null;
        }
    }

    private async Task QueryWindowsVideoControllerAsync(CancellationToken ct)
    {
        try
        {
            using var proc = Process.Start(new ProcessStartInfo
            {
                FileName = "powershell.exe",
                Arguments = "-NoProfile -NonInteractive -Command \"Get-CimInstance Win32_VideoController | Select-Object -First 1 -Property Name,AdapterRAM | ForEach-Object { $_.Name + '|' + $_.AdapterRAM }\"",
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            });
            if (proc is null) return;

            var text = await proc.StandardOutput.ReadToEndAsync(ct).ConfigureAwait(false);
            await proc.WaitForExitAsync(ct).ConfigureAwait(false);

            var line = text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
            if (string.IsNullOrWhiteSpace(line)) return;

            var parts = line.Split('|');
            _cachedAdapterName = parts[0].Trim();
            if (parts.Length >= 2 && double.TryParse(parts[1].Trim(), CultureInfo.InvariantCulture, out var ramBytes) && ramBytes > 0)
                _cachedVramTotalGb = Math.Round(ramBytes / (1024.0 * 1024.0 * 1024.0), 1);

            _cachedIsIgpu = IsIntegratedName(_cachedAdapterName);
        }
        catch
        {
            // Keep default label
        }
    }

    private static bool IsIntegratedName(string name) =>
        name.Contains("Intel", StringComparison.OrdinalIgnoreCase)
        || name.Contains("Radeon(TM) Graphics", StringComparison.OrdinalIgnoreCase)
        || name.Contains("Vega", StringComparison.OrdinalIgnoreCase);
}
