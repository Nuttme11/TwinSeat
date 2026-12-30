using System.Diagnostics;
using System.Globalization;
using TwinSeat.Core.Abstractions;
using TwinSeat.Core.Models;

namespace TwinSeat.Win32;

/// <summary>
/// Queries NVIDIA GPU telemetry via <c>nvidia-smi</c> without pulling heavy native SDK dependencies.
/// Gracefully degrades on non-NVIDIA systems (e.g., dev laptops).
/// </summary>
public sealed class NvidiaTelemetryProvider : ITelemetryProvider
{
    public async Task<GpuTelemetrySnapshot> ReadGpuAsync(CancellationToken ct = default)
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

            if (proc is null)
                return Fallback();

            var output = await proc.StandardOutput.ReadToEndAsync(ct).ConfigureAwait(false);
            await proc.WaitForExitAsync(ct).ConfigureAwait(false);

            var line = output.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
            if (string.IsNullOrWhiteSpace(line))
                return Fallback();

            var parts = line.Split(',').Select(p => p.Trim()).ToArray();
            if (parts.Length < 4)
                return Fallback();

            var name = parts[0];
            var usedMb = double.TryParse(parts[1], CultureInfo.InvariantCulture, out var u) ? u : 0;
            var totalMb = double.TryParse(parts[2], CultureInfo.InvariantCulture, out var tot) ? tot : 0;
            var util = int.TryParse(parts[3], CultureInfo.InvariantCulture, out var g) ? g : 0;
            var isIgpu = name.Contains("Intel", StringComparison.OrdinalIgnoreCase)
                      || name.Contains("Radeon(TM) Graphics", StringComparison.OrdinalIgnoreCase);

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
            return Fallback();
        }
    }

    private static GpuTelemetrySnapshot Fallback() =>
        new("GPU telemetry unavailable (run on RTX host)", 0, 8.0, 0, 0, 2, false);
}
