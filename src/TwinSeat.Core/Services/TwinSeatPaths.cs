namespace TwinSeat.Core.Services;

/// <summary>
/// Centralized runtime filesystem paths under %LOCALAPPDATA%\TwinSeat.
/// </summary>
public static class TwinSeatPaths
{
    public const string PipeName = "TwinSeatControl";

    public static string RootDir =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "TwinSeat");

    public static string ConfigPath => Path.Combine(RootDir, "config.json");
    public static string DwmBackupPath => Path.Combine(RootDir, "dwm-backup.json");
    public static string SecureDesktopBackupPath => Path.Combine(RootDir, "secure-desktop-backup.json");
    public static string SunshineDir => Path.Combine(RootDir, "sunshine");
    public static string SunshineConfigPath => Path.Combine(SunshineDir, "sunshine.conf");
    public static string ProfilesRootDir => Path.Combine(RootDir, "Profiles");
    public static string UpdatesDir => Path.Combine(RootDir, "updates");
    public static string LogsDir => Path.Combine(RootDir, "logs");

    public static string Seat2AppsShortcutDir =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), "Seat2-Apps");

    public static void EnsureBaseDirectories()
    {
        Directory.CreateDirectory(RootDir);
        Directory.CreateDirectory(SunshineDir);
        Directory.CreateDirectory(ProfilesRootDir);
        Directory.CreateDirectory(UpdatesDir);
        Directory.CreateDirectory(LogsDir);
    }
}
