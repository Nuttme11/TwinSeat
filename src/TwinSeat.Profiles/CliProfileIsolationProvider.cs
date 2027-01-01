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
            var isSteam = profile.ExecutableName.Equals("steam.exe", StringComparison.OrdinalIgnoreCase);
            var psi = new ProcessStartInfo
            {
                FileName = exe,
                Arguments = args,
                WorkingDirectory = Path.GetDirectoryName(exe) ?? string.Empty,
                UseShellExecute = !isSteam
            };
            // Per cziberpv/second-seat FINDINGS.md: isolated Steam IPC name lets two Steams run side by side
            if (isSteam)
                psi.Environment["steam_master_ipc_name_override"] = "TwinSeat2";
            Process.Start(psi);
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

        var pf = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        var pf86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);

        // Discord uses Squirrel Update.exe --processStart Discord.exe
        if (profile.ExecutableName.Equals("Discord.exe", StringComparison.OrdinalIgnoreCase))
        {
            var discordUpdate = Path.Combine(local, "Discord", "Update.exe");
            if (File.Exists(discordUpdate))
                return discordUpdate;
        }

        var candidates = new List<string>
        {
            Path.Combine(pf, "Google", "Chrome", "Application", profile.ExecutableName),
            Path.Combine(pf86, "Google", "Chrome", "Application", profile.ExecutableName),
            Path.Combine(local, "Google", "Chrome", "Application", profile.ExecutableName),
            Path.Combine(pf86, "Microsoft", "Edge", "Application", profile.ExecutableName),
            Path.Combine(pf, "Microsoft", "Edge", "Application", profile.ExecutableName),
            Path.Combine(pf, "Mozilla Firefox", profile.ExecutableName),
            Path.Combine(pf86, "Mozilla Firefox", profile.ExecutableName),
            Path.Combine(pf86, "Steam", profile.ExecutableName),
            Path.Combine(pf, "Steam", profile.ExecutableName)
        };

        // Also check common alternate Steam drives (D:\Steam, E:\Steam, D:\Games\Steam)
        if (profile.ExecutableName.Equals("steam.exe", StringComparison.OrdinalIgnoreCase))
        {
            foreach (var drive in new[] { "C:", "D:", "E:", "F:" })
            {
                candidates.Add(Path.Combine(drive + "\\", "Steam", "steam.exe"));
                candidates.Add(Path.Combine(drive + "\\", "Games", "Steam", "steam.exe"));
            }
        }

        return candidates.FirstOrDefault(path =>
            File.Exists(path) &&
            Path.GetFileName(path).Equals(profile.ExecutableName, StringComparison.OrdinalIgnoreCase));
    }

    public static IReadOnlyList<SharedFolderInfo> DiscoverSharedFolders()
    {
        var desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
        var docs = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
        var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var downloads = Path.Combine(userProfile, "Downloads");

        var steamLibCandidates = new[]
        {
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Steam", "steamapps"),
            @"D:\SteamLibrary\steamapps",
            @"D:\Steam\steamapps",
            @"E:\SteamLibrary\steamapps"
        };
        var steamLib = steamLibCandidates.FirstOrDefault(Directory.Exists) ?? steamLibCandidates[0];

        return
        [
            new("desktop", "Рабочий стол", desktop, Directory.Exists(desktop)),
            new("documents", "Документы", docs, Directory.Exists(docs)),
            new("downloads", "Загрузки", downloads, Directory.Exists(downloads)),
            new("steamlib", "SteamLibrary", steamLib, Directory.Exists(steamLib))
        ];
    }

    private static string SanitizeSegment(string raw)
    {
        var invalid = Path.GetInvalidFileNameChars();
        return new string(raw.Where(ch => !invalid.Contains(ch)).ToArray());
    }
}
