using System.Diagnostics;
using TwinSeat.Core.Abstractions;
using TwinSeat.Core.Common;
using TwinSeat.Core.Models;
using TwinSeat.Core.Services;

namespace TwinSeat.Streaming;

/// <summary>
/// Manages the isolated Seat 2 streaming host (either portable Sunshine, an already-installed Apollo
/// running on a separate config/port block, or a user-chosen executable).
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

    public static string? DetectInstalledApolloExePath()
    {
        var pf = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        var pf86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);

        var candidates = new[]
        {
            Path.Combine(pf, "Apollo", "sunshine.exe"),
            Path.Combine(pf, "Apollo", "apollo.exe"),
            Path.Combine(pf86, "Apollo", "sunshine.exe"),
            Path.Combine(pf86, "Apollo", "apollo.exe"),
            Path.Combine(local, "Programs", "Apollo", "sunshine.exe"),
            Path.Combine(local, "Programs", "Apollo", "apollo.exe")
        };

        var found = candidates.FirstOrDefault(File.Exists);
        if (found is not null) return found;

        // Also inspect running Apollo / Sunshine main process path
        foreach (var procName in new[] { "apollo", "sunshine" })
        {
            try
            {
                foreach (var p in Process.GetProcessesByName(procName))
                {
                    var path = p.MainModule?.FileName;
                    if (!string.IsNullOrWhiteSpace(path)
                        && File.Exists(path)
                        && !path.Contains(@"\TwinSeat\", StringComparison.OrdinalIgnoreCase))
                    {
                        return path;
                    }
                }
            }
            catch { }
        }

        return null;
    }

    public static string? ResolveBackendExePath(AppConfig config)
    {
        return config.BackendMode switch
        {
            StreamingBackendMode.ExistingApollo => DetectInstalledApolloExePath(),
            StreamingBackendMode.CustomExe when !string.IsNullOrWhiteSpace(config.CustomBackendExePath) && File.Exists(config.CustomBackendExePath)
                => config.CustomBackendExePath,
            _ => Path.Combine(ResolveSunshineDir(config), "sunshine.exe") is var p && File.Exists(p) ? p : null
        };
    }

    public async Task<Result<string>> EnsureConfigAsync(
        AppConfig config,
        StreamingPortBlock ports,
        string? bindIp,
        CancellationToken ct = default)
    {
        try
        {
            var configDir = ResolveSunshineDir(config);
            Directory.CreateDirectory(configDir);

            // Ensure apps.json exists so Sunshine/Apollo never logs missing file_apps errors
            var appsPath = Path.Combine(configDir, "apps.json");
            if (!File.Exists(appsPath))
            {
                await File.WriteAllTextAsync(appsPath, """{"env":{},"apps":[{"name":"Desktop","image-path":"desktop.png"}]}""", ct)
                    .ConfigureAwait(false);
            }

            var confPath = Path.Combine(configDir, "sunshine.conf");
            var isolatedConfig = config with { SunshineDirectory = configDir };
            var content = SunshineConfigGenerator.Generate(isolatedConfig, ports, bindIp);
            await File.WriteAllTextAsync(confPath, content, ct).ConfigureAwait(false);
            return Result<string>.Success(confPath);
        }
        catch (Exception ex)
        {
            return Result<string>.Failure($"Failed to write streaming config: {ex.Message}", "SUNSHINE_CONF_FAILED");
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

        var exePath = ResolveBackendExePath(config);
        if (string.IsNullOrWhiteSpace(exePath) || !File.Exists(exePath))
        {
            return Result.Failure(
                $"Streaming backend executable not found for mode {config.BackendMode}.",
                "BACKEND_MISSING");
        }

        try
        {
            Directory.CreateDirectory(TwinSeatPaths.LogsDir);
            var logPath = Path.Combine(TwinSeatPaths.LogsDir, "sunshine-seat2.log");
            LastLogFilePath = logPath;
            File.WriteAllText(logPath, $"[{DateTime.Now:HH:mm:ss}] Starting ({config.BackendMode}) {exePath} \"{confResult.Value}\"{Environment.NewLine}");

            var proc = new Process
            {
                StartInfo = new ProcessStartInfo
                {
                    FileName = exePath,
                    Arguments = $"\"{confResult.Value}\"",
                    WorkingDirectory = Path.GetDirectoryName(exePath) ?? ResolveSunshineDir(config),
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
                lock (logLock) { try { File.AppendAllText(logPath, line + Environment.NewLine); } catch { } }
            }

            proc.OutputDataReceived += (_, e) => AppendLog(e.Data);
            proc.ErrorDataReceived += (_, e) => AppendLog(e.Data);

            if (!proc.Start())
                return Result.Failure($"OS failed to spawn {Path.GetFileName(exePath)}.", "SUNSHINE_SPAWN_FAILED");

            proc.BeginOutputReadLine();
            proc.BeginErrorReadLine();
            _process = proc;

            await Task.Delay(1500, ct).ConfigureAwait(false);
            if (proc.HasExited)
            {
                var tail = ReadTail(logPath, 6);
                return Result.Failure(
                    $"{Path.GetFileName(exePath)} exited immediately (code {proc.ExitCode}). {tail}",
                    "SUNSHINE_EXITED");
            }

            return Result.Success();
        }
        catch (Exception ex)
        {
            return Result.Failure($"Failed to start backend: {ex.Message}", "SUNSHINE_START_ERROR");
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

    /// <summary>
    /// Safely resets ONLY the Seat 2 Sunshine/Apollo Web-UI login and password
    /// without touching Seat 1 (primary Apollo) or existing Moonlight pairings.
    /// After restarting Seat 2, opening PIN UI prompts the user to create a new login &amp; password.
    /// </summary>
    public static Result<int> ResetWebUiCredentials(AppConfig config)
    {
        try
        {
            var dir = ResolveSunshineDir(config);
            if (!Directory.Exists(dir))
                return Result<int>.Success(0);

            var cleared = 0;
            foreach (var credFile in new[] { "sunshine_credentials.json", "credentials.json" })
            {
                var path = Path.Combine(dir, credFile);
                if (File.Exists(path))
                {
                    File.Delete(path);
                    cleared++;
                }
            }

            // Legacy Sunshine/Apollo stores username/password/salt inside sunshine_state.json;
            // strip ONLY those keys while preserving named_devices & uniqueid so Moonlight stays paired!
            var statePath = Path.Combine(dir, "sunshine_state.json");
            if (File.Exists(statePath))
            {
                var raw = File.ReadAllText(statePath);
                var node = System.Text.Json.Nodes.JsonNode.Parse(raw) as System.Text.Json.Nodes.JsonObject;
                if (node is not null)
                {
                    var changed = StripCredentialKeys(node);
                    if (node["root"] is System.Text.Json.Nodes.JsonObject rootObj)
                        changed |= StripCredentialKeys(rootObj);

                    if (changed)
                    {
                        File.Copy(statePath, statePath + ".bak", overwrite: true);
                        File.WriteAllText(statePath, node.ToJsonString(new System.Text.Json.JsonSerializerOptions { WriteIndented = true }));
                        cleared++;
                    }
                }
            }

            return Result<int>.Success(cleared);
        }
        catch (Exception ex)
        {
            return Result<int>.Failure($"Не удалось сбросить пароль Sunshine/Apollo: {ex.Message}", "CREDS_RESET_FAILED");
        }
    }

    private static bool StripCredentialKeys(System.Text.Json.Nodes.JsonObject obj)
    {
        var changed = false;
        foreach (var key in new[] { "username", "password", "salt" })
        {
            if (obj.Remove(key))
                changed = true;
        }
        return changed;
    }

    private static string ReadTail(string path, int maxLines)
    {
        try { return string.Join(" | ", File.ReadAllLines(path).TakeLast(maxLines)); }
        catch { return ""; }
    }
}
