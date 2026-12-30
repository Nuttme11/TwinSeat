using System.Diagnostics;
using TwinSeat.Core.Abstractions;
using TwinSeat.Core.Common;
using TwinSeat.Core.Models;
using TwinSeat.Core.Services;

namespace TwinSeat.Streaming;

/// <summary>
/// Manages the lifecycle of the portable Sunshine executable running inside Seat 2.
/// </summary>
public sealed class SunshineHostManager : IStreamingHostManager
{
    private Process? _process;

    public bool IsRunning
    {
        get
        {
            try
            {
                return _process is { HasExited: false };
            }
            catch
            {
                return false;
            }
        }
    }

    public async Task<Result<string>> EnsureConfigAsync(
        AppConfig config,
        StreamingPortBlock ports,
        string? bindIp,
        CancellationToken ct = default)
    {
        try
        {
            var sunshineDir = ResolveSunshineDir(config);
            Directory.CreateDirectory(sunshineDir);

            var confPath = Path.Combine(sunshineDir, "sunshine.conf");
            var content = SunshineConfigGenerator.Generate(config, ports, bindIp);
            await File.WriteAllTextAsync(confPath, content, ct).ConfigureAwait(false);
            return Result<string>.Success(confPath);
        }
        catch (Exception ex)
        {
            return Result<string>.Failure($"Failed to write Sunshine config: {ex.Message}", "SUNSHINE_CONF_FAILED");
        }
    }

    public async Task<Result> StartAsync(
        AppConfig config,
        StreamingPortBlock ports,
        string? bindIp,
        CancellationToken ct = default)
    {
        if (IsRunning)
            return Result.Success();

        var confResult = await EnsureConfigAsync(config, ports, bindIp, ct).ConfigureAwait(false);
        if (!confResult.IsSuccess)
            return Result.Failure(confResult.ErrorMessage!, confResult.ErrorCode);

        var sunshineDir = ResolveSunshineDir(config);
        var exePath = Path.Combine(sunshineDir, "sunshine.exe");
        if (!File.Exists(exePath))
        {
            return Result.Failure(
                $"Portable sunshine.exe not found at '{exePath}'. Place portable Sunshine there and restart Seat 2.",
                "SUNSHINE_MISSING");
        }

        try
        {
            _process = Process.Start(new ProcessStartInfo
            {
                FileName = exePath,
                Arguments = $"\"{confResult.Value}\"",
                WorkingDirectory = sunshineDir,
                UseShellExecute = false,
                CreateNoWindow = true
            });

            return _process is null
                ? Result.Failure("OS failed to spawn sunshine.exe.", "SUNSHINE_SPAWN_FAILED")
                : Result.Success();
        }
        catch (Exception ex)
        {
            return Result.Failure($"Failed to start sunshine.exe: {ex.Message}", "SUNSHINE_START_ERROR");
        }
    }

    public Task StopAsync(CancellationToken ct = default)
    {
        try
        {
            if (_process is { HasExited: false })
            {
                _process.Kill(entireProcessTree: true);
                _process.WaitForExit(3000);
            }
        }
        catch
        {
            // Process already terminated
        }
        finally
        {
            _process?.Dispose();
            _process = null;
        }

        return Task.CompletedTask;
    }

    public static string ResolveSunshineDir(AppConfig config) =>
        string.IsNullOrWhiteSpace(config.SunshineDirectory)
            ? TwinSeatPaths.SunshineDir
            : config.SunshineDirectory;
}
