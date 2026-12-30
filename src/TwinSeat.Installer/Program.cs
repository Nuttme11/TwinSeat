using TwinSeat.Core.Services;

namespace TwinSeat.Installer;

internal static class Program
{
    [STAThread]
    private static void Main()
    {
        TwinSeatPaths.EnsureBaseDirectories();
        var logPath = Path.Combine(TwinSeatPaths.LogsDir, "installer.log");

        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
        Application.ThreadException += (_, e) =>
        {
            TryLog(logPath, $"UI exception: {e.Exception}");
            MessageBox.Show($"Ошибка установщика TwinSeat:\n{e.Exception.Message}\n\nЛог: {logPath}", "TwinSeat/02 — Installer", MessageBoxButtons.OK, MessageBoxIcon.Error);
        };
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
        {
            var ex = e.ExceptionObject as Exception;
            TryLog(logPath, $"Fatal exception: {ex}");
            if (ex is not null)
                MessageBox.Show($"Критическая ошибка установщика:\n{ex.Message}\n\nЛог: {logPath}", "TwinSeat/02 — Installer", MessageBoxButtons.OK, MessageBoxIcon.Error);
        };

        ApplicationConfiguration.Initialize();
        Application.Run(new InstallerForm(logPath));
    }

    private static void TryLog(string path, string msg)
    {
        try { File.AppendAllText(path, $"[{DateTime.Now:HH:mm:ss}] {msg}{Environment.NewLine}"); } catch { }
    }
}
