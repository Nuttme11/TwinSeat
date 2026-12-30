using System.Diagnostics;
using TwinSeat.Core.Abstractions;
using TwinSeat.Core.Common;
using TwinSeat.Core.Models;

namespace TwinSeat.Profiles;

/// <summary>
/// Creates isolated launcher shortcuts (.lnk) inside Desktop\Seat2-Apps without altering original desktop icons.
/// </summary>
public sealed class ShortcutGenerator(IAppIsolationProvider provider)
{
    public Result<int> GenerateAll(IEnumerable<AppProfileSpec> profiles, string shortcutDir, string profileRootDir)
    {
        try
        {
            Directory.CreateDirectory(shortcutDir);
            var created = 0;

            foreach (var profile in profiles)
            {
                if (string.IsNullOrWhiteSpace(profile.ExecutableName) || profile.Mode == AppIsolationMode.NativeDirect)
                    continue;

                var exe = CliProfileIsolationProvider.ResolveExecutablePath(profile);
                if (string.IsNullOrWhiteSpace(exe))
                    continue;

                var args = provider.BuildArguments(profile, profileRootDir);
                var lnkPath = Path.Combine(shortcutDir, $"{profile.DisplayName} (Seat2).lnk");

                var ps = $"""
                    $ws = New-Object -ComObject WScript.Shell
                    $s = $ws.CreateShortcut('{lnkPath.Replace("'", "''")}')
                    $s.TargetPath = '{exe.Replace("'", "''")}'
                    $s.Arguments = '{args.Replace("'", "''")}'
                    $s.WorkingDirectory = '{Path.GetDirectoryName(exe)?.Replace("'", "''") ?? ""}'
                    $s.Save()
                    """;

                using var proc = Process.Start(new ProcessStartInfo
                {
                    FileName = "powershell.exe",
                    Arguments = $"-NoProfile -NonInteractive -Command \"{ps.Replace("\r", " ").Replace("\n", "; ")}\"",
                    UseShellExecute = false,
                    CreateNoWindow = true
                });
                proc?.WaitForExit(5000);
                if (File.Exists(lnkPath))
                    created++;
            }

            return Result<int>.Success(created);
        }
        catch (Exception ex)
        {
            return Result<int>.Failure($"Shortcut generation failed: {ex.Message}", "SHORTCUT_FAILED");
        }
    }
}
