using System.Reflection;
using TwinSeat.Core.Models;
using TwinSeat.Core.Services;
using TwinSeat.Streaming;
using TwinSeat.Win32;

namespace TwinSeat.App;

internal static class Program
{
    public static string CurrentVersion =>
        typeof(Program).Assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
            .Split('+')[0]
        ?? typeof(Program).Assembly.GetName().Version?.ToString(3)
        ?? "0.1.0";

    [STAThread]
    private static void Main(string[] args)
    {
        TwinSeatPaths.EnsureBaseDirectories();

        // Seat-agent mode: runs silently inside the Child Session and hosts portable Sunshine.
        if (args.Any(a => a.Equals("--seat", StringComparison.OrdinalIgnoreCase)))
        {
            RunSeatAgentAsync().GetAwaiter().GetResult();
            return;
        }

        // Single-instance guard for Host UI mode.
        using var mutex = new Mutex(initiallyOwned: true, @"Local\TwinSeatHostSingleInstance", out var createdNew);
        if (!createdNew)
            return;

        ApplicationConfiguration.Initialize();
        var startMinimized = args.Any(a => a.Equals("--minimized", StringComparison.OrdinalIgnoreCase));
        Application.Run(new MainForm(startMinimized));
    }

    private static async Task RunSeatAgentAsync()
    {
        var store = new ConfigStore(TwinSeatPaths.ConfigPath);
        var config = await store.LoadAsync();
        var inspector = new WindowsNetworkInspector();
        var allocator = new PortAllocator(inspector);
        var streaming = new SunshineHostManager();
        var portsResult = allocator.Allocate(config.BasePort);
        var ports = portsResult.IsSuccess ? portsResult.Value! : new StreamingPortBlock(config.BasePort);
        var tailscaleIp = inspector.DetectTailscaleIpv4();

        await streaming.StartAsync(config, ports, tailscaleIp);

        using var cts = new CancellationTokenSource();
        AppDomain.CurrentDomain.ProcessExit += (_, _) => cts.Cancel();

        while (!cts.IsCancellationRequested)
        {
            var reply = await NamedPipeControlServer.SendCommandAsync($"HEARTBEAT|{ProcessId()}|{streaming.IsRunning}");
            if (string.Equals(reply, "RESTART_SUNSHINE", StringComparison.OrdinalIgnoreCase))
            {
                await streaming.StopAsync();
                await streaming.StartAsync(config, ports, tailscaleIp);
            }
            else if (string.Equals(reply, "STOP", StringComparison.OrdinalIgnoreCase))
            {
                break;
            }

            try
            {
                await Task.Delay(TimeSpan.FromSeconds(3), cts.Token);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }

        await streaming.StopAsync();
    }

    private static int ProcessId() => Environment.ProcessId;
}
