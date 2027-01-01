using System.Reflection;
using TwinSeat.Core.Models;
using TwinSeat.Core.Services;
using TwinSeat.Streaming;
using TwinSeat.Win32;

namespace TwinSeat.App;

internal static class Program
{
    public const string ShowWindowEventName = @"Local\TwinSeatShowWindowEvent";

    public static string CurrentVersion =>
        typeof(Program).Assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
            .Split('+')[0]
        ?? typeof(Program).Assembly.GetName().Version?.ToString(3)
        ?? "0.3.12";

    [STAThread]
    private static void Main(string[] args)
    {
        TwinSeatPaths.EnsureBaseDirectories();
        var logger = new AppLogger(TwinSeatPaths.LogsDir);

        // Session-guarded startup mode: exits in 1ms on main console session;
        // inside a Windows Child Session automatically spawns Sunshine Seat 2!
        if (args.Any(a => a.Equals("--auto-seat-if-child", StringComparison.OrdinalIgnoreCase)))
        {
            if (!WindowsChildSessionManager.IsCurrentProcessInChildSession())
                return;

            logger.Info($"Auto-seat triggered inside Child Session #{System.Diagnostics.Process.GetCurrentProcess().SessionId}");
            RunSeatAgentAsync(logger).GetAwaiter().GetResult();
            return;
        }

        // Direct Seat-agent mode (supports optional --port <basePort> so Host & Seat always agree!)
        if (args.Any(a => a.Equals("--seat", StringComparison.OrdinalIgnoreCase)))
        {
            var explicitPort = ParseExplicitPort(args);
            logger.Info($"Starting Seat-agent in session #{System.Diagnostics.Process.GetCurrentProcess().SessionId} (portArg={explicitPort?.ToString() ?? "auto"})");
            RunSeatAgentAsync(logger, explicitPort).GetAwaiter().GetResult();
            return;
        }

        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
        Application.ThreadException += (_, e) =>
        {
            logger.Error($"UI thread exception: {e.Exception}");
            if (e.Exception is ObjectDisposedException or System.Runtime.InteropServices.COMException)
                return; // harmless during Windows reboot / WebView2 teardown
            MessageBox.Show($"Ошибка в TwinSeat:\n{e.Exception.Message}\n\nЛог:\n{logger.LogFilePath}", "TwinSeat — Ошибка", MessageBoxButtons.OK, MessageBoxIcon.Error);
        };
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
        {
            var ex = e.ExceptionObject as Exception;
            logger.Error($"Fatal unhandled exception: {ex}");
            if (ex is not null)
                MessageBox.Show($"Критическая ошибка TwinSeat:\n{ex.Message}\n\nЛог:\n{logger.LogFilePath}", "TwinSeat — Ошибка", MessageBoxButtons.OK, MessageBoxIcon.Error);
        };

        using var mutex = new Mutex(initiallyOwned: true, @"Local\TwinSeatHostSingleInstance", out var createdNew);
        if (!createdNew)
        {
            logger.Info("Second instance detected — signaling existing window to show.");
            try
            {
                if (EventWaitHandle.TryOpenExisting(ShowWindowEventName, out var showEvent))
                {
                    showEvent.Set();
                    showEvent.Dispose();
                }
            }
            catch { }
            return;
        }

        ApplicationConfiguration.Initialize();
        var startMinimized = args.Any(a => a.Equals("--minimized", StringComparison.OrdinalIgnoreCase));
        Application.Run(new MainForm(startMinimized, logger));
    }

    private static int? ParseExplicitPort(string[] args)
    {
        for (var i = 0; i < args.Length - 1; i++)
        {
            if (args[i].Equals("--port", StringComparison.OrdinalIgnoreCase) &&
                int.TryParse(args[i + 1], out var p) && p is >= 1024 and <= 65000)
                return p;
        }
        return null;
    }

    private static async Task RunSeatAgentAsync(AppLogger logger, int? explicitPort = null)
    {
        var store = new ConfigStore(TwinSeatPaths.ConfigPath);
        var config = await store.LoadAsync();
        var inspector = new WindowsNetworkInspector();
        var allocator = new PortAllocator(inspector);
        var streaming = new SunshineHostManager();
        var ports = explicitPort.HasValue
            ? new StreamingPortBlock(explicitPort.Value)
            : (allocator.Allocate(config.BasePort) is { IsSuccess: true, Value: not null } pr ? pr.Value : new StreamingPortBlock(config.BasePort));
        var tailscaleIp = inspector.DetectTailscaleIpv4();

        var startRes = await streaming.StartAsync(config, ports, tailscaleIp);
        if (startRes.IsSuccess)
            logger.Info($"Seat-agent started Sunshine on port {ports.HttpPort} (IP: {tailscaleIp ?? "LAN"})");
        else
            logger.Error($"Seat-agent Sunshine failed: {startRes.ErrorMessage}");

        using var cts = new CancellationTokenSource();
        AppDomain.CurrentDomain.ProcessExit += (_, _) => cts.Cancel();

        while (!cts.IsCancellationRequested)
        {
            var status = startRes.IsSuccess ? streaming.IsRunning.ToString() : $"ERR:{startRes.ErrorMessage}";
            var reply = await NamedPipeControlServer.SendCommandAsync($"HEARTBEAT|{Environment.ProcessId}|{status}");
            if (string.Equals(reply, "RESTART_SUNSHINE", StringComparison.OrdinalIgnoreCase))
            {
                logger.Info("Seat-agent received RESTART_SUNSHINE command.");
                await streaming.StopAsync();
                startRes = await streaming.StartAsync(config, ports, tailscaleIp);
            }
            else if (string.Equals(reply, "STOP", StringComparison.OrdinalIgnoreCase))
            {
                logger.Info("Seat-agent received STOP command.");
                break;
            }

            try { await Task.Delay(TimeSpan.FromSeconds(2), cts.Token); }
            catch (OperationCanceledException) { break; }
        }

        await streaming.StopAsync();
    }
}
