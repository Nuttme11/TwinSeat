using System.Diagnostics;
using TwinSeat.Core.Abstractions;
using TwinSeat.Core.Common;
using TwinSeat.Core.Models;

namespace TwinSeat.Profiles;

/// <summary>
/// MVP isolation provider using CLI profile flags (zero external drivers or sandboxes).
/// Leaves shared user folders untouched while isolating browser/app sessions and caches.
/// </summary>
public sealed class CliProfileIsolationProvider : IAppIsolationProvider
{
    public string ProviderName => "CLI-Profiles";

    public bool Supports(AppIsolationMode mode) =>
        mode is AppIsolationMode.CliProfile or AppIsolationMode.NativeDirect;

    public string BuildArguments(AppProfileSpec profile, string profileRootDir)
    {
        ArgumentNullException.ThrowIfNull(profile);
        if (profile.Mode == AppIsolationMode.NativeDirect)
            return string.Empty;

        var profileDir = Path.Combine(profileRootDir, SanitizeSegment(profile.Id));
        return (profile.ArgumentsTemplate ?? string.Empty)
            .Replace("{profileDir}", profileDir, StringComparison.OrdinalIgnoreCase);
    }

    public Result Launch(AppProfileSpec profile, string profileRootDir)
    {
        ArgumentNullException.ThrowIfNull(profile);
        if (!Supports(profile.Mode))
            return Result.Failure($"Mode '{profile.Mode}' requires a future provider (e.g. Sandboxie-Plus).", "MODE_NOT_SUPPORTED");

        var exe = ResolveExecutablePath(profile);
        if (string.IsNullOrWhiteSpace(exe))
            return Result.Failure($"Executable '{profile.ExecutableName}' was not found.", "EXE_NOT_FOUND");

        try
        {
            var profileDir = Path.Combine(profileRootDir, SanitizeSegment(profile.Id));
            if (profile.Mode == AppIsolationMode.CliProfile)
                Directory.CreateDirectory(profileDir);

            var args = BuildArguments(profile, profileRootDir);
            Process.Start(new ProcessStartInfo
            {
                FileName = exe,
                Arguments = args,
                UseShellExecute = true
            });
            return Result.Success();
        }
        catch (Exception ex)
        {
            return Result.Failure($"Failed to launch {profile.DisplayName}: {ex.Message}", "LAUNCH_FAILED");
        }
    }

    public static string? ResolveExecutablePath(AppProfileSpec profile)
    {
        if (!string.IsNullOrWhiteSpace(profile.ExplicitExecutablePath) && File.Exists(profile.ExplicitExecutablePath))
            return profile.ExplicitExecutablePath;

        if (string.IsNullOrWhiteSpace(profile.ExecutableName))
            return null;

        var candidates = new[]
        {
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Google", "Chrome", "Application", profile.ExecutableName),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Google", "Chrome", "Application", profile.ExecutableName),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Mozilla Firefox", profile.ExecutableName),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Steam", profile.ExecutableName),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Steam", profile.ExecutableName),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Discord", "Update.exe")
        };

        foreach (var path in candidates)
        {
            if (File.Exists(path) && Path.GetFileName(path).Equals(profile.ExecutableName, StringComparison.OrdinalIgnoreCase))
                return path;
        }

        return null;
    }

    private static string SanitizeSegment(string raw)
    {
        var invalid = Path.GetInvalidFileNameChars();
        return new string(raw.Where(ch => !invalid.Contains(ch)).ToArray());
    }
}
