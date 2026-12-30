using System.Diagnostics;
using TwinSeat.Core.Abstractions;
using TwinSeat.Core.Common;
using TwinSeat.Core.Models;
using TwinSeat.Core.Services;

namespace TwinSeat.Streaming;

/// <summary>
/// Manages the lifecycle of the portable Sunshine executable running inside Seat 2,
/// capturing stdout/stderr to <c>sunshine-seat2.log</c> and detecting immediate crashes.
/// </summary>
public sealed class SunshineHostManager : IStreamingHostManager
{
    private Process? _process;

    public bool IsRunning
    {
        get
        {
            try { return _process is { HasExited: false }; }
            catch { return false; }
        }
    }

    public string? LastLogFilePath { get; private set; }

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
                $"Portable sunshine.exe not found at '{exePath}'.",
                "SUNSHINE_MISSING");
        }

        try
        {
            Directory.CreateDirectory(TwinSeatPaths.LogsDir);
            var logPath = Path.Combine(TwinSeatPaths.LogsDir, "sunshine-seat2.log");
            LastLogFilePath = logPath;
            File.WriteAllText(logPath, $"[{DateTime.Now:HH:mm:ss}] Starting {exePath} \"{confResult.Value}\"{Environment.NewLine}");

            var proc = new Process
            {
                StartInfo = new ProcessStartInfo
                {
                    FileName = exePath,
                    Arguments = $"\"{confResult.Value}\"",
                    WorkingDirectory = sunshineDir,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                },
                EnableRaisingEvents = true
            };

            var logLock = new object();
            void AppendLog(string? line)
            {
                if (string.IsNullOrEmpty(line)) return;
                lock (logLock)
                {
                    try { File.AppendAllText(logPath, line + Environment.NewLine); } catch { }
                }
            }

            proc.OutputDataReceived += (_, e) => AppendLog(e.Data);
            proc.ErrorDataReceived += (_, e) => AppendLog(e.Data);

            if (!proc.Start())
                return Result.Failure("OS failed to spawn sunshine.exe.", "SUNSHINE_SPAWN_FAILED");

            proc.BeginOutputReadLine();
            proc.BeginErrorReadLine();
            _process = proc;

            // Verify Sunshine stays alive instead of crashing silently on bad config
            await Task.Delay(1500, ct).ConfigureAwait(false);
            if (proc.HasExited)
            {
                var tail = ReadTail(logPath, 6);
                return Result.Failure(
                    $"sunshine.exe exited immediately (code {proc.ExitCode}). {tail}",
                    "SUNSHINE_EXITED");
            }

            return Result.Success();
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
        catch { }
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

    private static string ReadTail(string path, int maxLines)
    {
        try
        {
            var lines = File.ReadAllLines(path);
            return string.Join(" | ", lines.TakeLast(maxLines));
        }
        catch { return ""; }
    }
}
