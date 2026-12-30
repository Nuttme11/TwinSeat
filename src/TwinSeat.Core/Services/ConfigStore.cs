using System.Text.Json;
using System.Text.Json.Serialization;
using TwinSeat.Core.Common;
using TwinSeat.Core.Models;

namespace TwinSeat.Core.Services;

/// <summary>
/// Thread-safe JSON persistence for <see cref="AppConfig"/> with schema validation.
/// </summary>
public sealed class ConfigStore(string configPath)
{
    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly SemaphoreSlim _gate = new(1, 1);

    public string ConfigPath => configPath;

    public async Task<AppConfig> LoadAsync(CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!File.Exists(configPath))
                return new AppConfig();

            await using var stream = File.OpenRead(configPath);
            var loaded = await JsonSerializer.DeserializeAsync<AppConfig>(stream, SerializerOptions, ct)
                .ConfigureAwait(false);

            return loaded is null ? new AppConfig() : Normalize(loaded);
        }
        catch
        {
            return new AppConfig();
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<Result> SaveAsync(AppConfig config, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(config);
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var dir = Path.GetDirectoryName(configPath);
            if (!string.IsNullOrWhiteSpace(dir))
                Directory.CreateDirectory(dir);

            var normalized = Normalize(config);
            var tempPath = configPath + ".tmp";
            await using (var stream = File.Create(tempPath))
            {
                await JsonSerializer.SerializeAsync(stream, normalized, SerializerOptions, ct)
                    .ConfigureAwait(false);
            }

            File.Move(tempPath, configPath, overwrite: true);
            return Result.Success();
        }
        catch (Exception ex)
        {
            return Result.Failure($"Failed to save config: {ex.Message}", "CONFIG_SAVE_FAILED");
        }
        finally
        {
            _gate.Release();
        }
    }

    public static AppConfig Normalize(AppConfig config)
    {
        var safePort = config.BasePort is >= 1024 and <= 65000 ? config.BasePort : 48989;
        var safeFps = config.TargetFps is >= 30 and <= 240 ? config.TargetFps : 60;
        var theme = config.Theme ?? new ThemeConfig();
        var safeTheme = theme with
        {
            Lang = theme.Lang is "ru" or "en" ? theme.Lang : "ru",
            Accent = IsValidHexColor(theme.Accent) ? theme.Accent.ToLowerInvariant() : "#b5ff7c",
            Dim = Math.Clamp(theme.Dim, 0, 85),
            Blur = Math.Clamp(theme.Blur, 0, 16),
            Opacity = Math.Clamp(theme.Opacity, 42, 98),
            PixelSize = theme.PixelSize is 4 or 6 or 9 ? theme.PixelSize : 6
        };

        return config with
        {
            BasePort = safePort,
            TargetFps = safeFps,
            TargetWidth = Math.Clamp(config.TargetWidth, 640, 3840),
            TargetHeight = Math.Clamp(config.TargetHeight, 480, 2160),
            GitHubRepo = NormalizeRepoSlug(config.GitHubRepo),
            Theme = safeTheme,
            Profiles = config.Profiles is { Count: > 0 } ? config.Profiles : AppConfig.DefaultProfiles()
        };
    }

    public static bool IsValidHexColor(string? value)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length != 7 || value[0] != '#')
            return false;
        for (var i = 1; i < 7; i++)
        {
            var c = value[i];
            var isHex = (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F');
            if (!isHex) return false;
        }
        return true;
    }

    public static string NormalizeRepoSlug(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return string.Empty;
        var trimmed = raw.Trim();
        if (trimmed.StartsWith("https://github.com/", StringComparison.OrdinalIgnoreCase))
            trimmed = trimmed["https://github.com/".Length..];
        trimmed = trimmed.Trim('/').Replace(".git", "", StringComparison.OrdinalIgnoreCase);
        var parts = trimmed.Split('/', StringSplitOptions.RemoveEmptyEntries);
        return parts.Length == 2 ? $"{parts[0]}/{parts[1]}" : string.Empty;
    }
}
