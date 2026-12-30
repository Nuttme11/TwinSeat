using System.Drawing;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;
using TwinSeat.Core.Models;
using TwinSeat.Core.Services;
using TwinSeat.Core.Updates;
using TwinSeat.Profiles;
using TwinSeat.Streaming;
using TwinSeat.Win32;

namespace TwinSeat.App;

/// <summary>
/// Main Host-mode window: WinForms tray icon + embedded WebView2 hosting the Pixel Brutalist UI.
/// Pauses the background pixel canvas automatically when minimized/hidden in tray (~0% GPU/CPU).
/// </summary>
public sealed class MainForm : Form
{
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly ConfigStore _configStore = new(TwinSeatPaths.ConfigPath);
    private readonly WindowsNetworkInspector _network = new();
    private readonly PortAllocator _portAllocator;
    private readonly WindowsChildSessionManager _sessionManager = new();
    private readonly SunshineHostManager _sunshine = new();
    private readonly RegistryTweakService _dwmTweaks = new(TwinSeatPaths.DwmBackupPath);
    private readonly NvidiaTelemetryProvider _telemetry = new();
    private readonly CliProfileIsolationProvider _isolationProvider = new();
    private readonly ShortcutGenerator _shortcutGenerator;
    private readonly NamedPipeControlServer _pipeServer = new();
    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(25) };
    private readonly GitHubReleaseUpdater _updater;
    private readonly RestartBackoff _restartBackoff = new(maxRetries: 3, baseDelaySeconds: 3);

    private readonly WebView2 _webView = new() { Dock = DockStyle.Fill };
    private readonly NotifyIcon _trayIcon;
    private readonly System.Windows.Forms.Timer _statusTimer = new() { Interval = 2500 };

    private AppConfig _config = new();
    private StreamingPortBlock _activePorts = new(PortAllocator.DefaultSeat2BasePort);
    private UpdateCheckResult? _latestUpdate;
    private string? _lastError;
    private bool _seatSunshineReportedRunning;
    private bool _allowExit;
    private bool _pendingSeatRestart;

    public MainForm(bool startMinimized)
    {
        _portAllocator = new PortAllocator(_network);
        _shortcutGenerator = new ShortcutGenerator(_isolationProvider);
        _updater = new GitHubReleaseUpdater(_http);

        Text = $"TwinSeat/02 — v{Program.CurrentVersion}";
        Width = 1180;
        Height = 780;
        MinimumSize = new Size(760, 520);
        BackColor = Color.FromArgb(17, 19, 19);
        StartPosition = FormStartPosition.CenterScreen;

        Controls.Add(_webView);

        _trayIcon = BuildTrayIcon();
        _statusTimer.Tick += async (_, _) => await PushStatusAsync();

        Load += async (_, _) =>
        {
            await InitializeAsync();
            if (startMinimized)
                HideToTray();
        };

        FormClosing += (_, e) =>
        {
            if (!_allowExit && e.CloseReason == CloseReason.UserClosing)
            {
                e.Cancel = true;
                HideToTray();
            }
        };

        Resize += async (_, _) =>
        {
            if (WindowState == FormWindowState.Minimized)
                await SetUiPausedAsync(true);
            else if (Visible)
                await SetUiPausedAsync(false);
        };
    }

    private NotifyIcon BuildTrayIcon()
    {
        var menu = new ContextMenuStrip();
        menu.Items.Add("Открыть панель TwinSeat", null, (_, _) => ShowFromTray());
        menu.Items.Add("Перезапустить Seat 2", null, async (_, _) => await RestartSeat2Async());
        menu.Items.Add("Скопировать адрес Moonlight", null, (_, _) => CopyMoonlightAddress());
        menu.Items.Add("Проверить обновления GitHub", null, async (_, _) => await CheckForUpdatesAsync(notifyUser: true));
        menu.Items.Add("Откатить твик DWM", null, (_, _) => RollbackDwm());
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Выход (остановить Seat 2)", null, async (_, _) => await ExitAppAsync());

        return new NotifyIcon
        {
            Text = "TwinSeat/02",
            Icon = SystemIcons.Application,
            ContextMenuStrip = menu,
            Visible = true
        };
    }

    private async Task InitializeAsync()
    {
        _config = await _configStore.LoadAsync();
        var portResult = _portAllocator.Allocate(_config.BasePort);
        if (portResult.IsSuccess)
            _activePorts = portResult.Value!;
        else
            _lastError = portResult.ErrorMessage;

        _pipeServer.Start(async cmd =>
        {
            if (cmd.StartsWith("HEARTBEAT|", StringComparison.OrdinalIgnoreCase))
            {
                var parts = cmd.Split('|');
                _seatSunshineReportedRunning = parts.Length >= 3 && bool.TryParse(parts[2], out var r) && r;
                if (_pendingSeatRestart)
                {
                    _pendingSeatRestart = false;
                    return "RESTART_SUNSHINE";
                }
                return "OK";
            }
            return "UNKNOWN";
        });

        _trayIcon.DoubleClick += (_, _) => ShowFromTray();

        await InitializeWebViewAsync();
        _statusTimer.Start();
        await PushStatusAsync();

        if (_config.AutoCheckUpdates && !string.IsNullOrWhiteSpace(_config.GitHubRepo))
            _ = CheckForUpdatesAsync(notifyUser: false);
    }

    private async Task InitializeWebViewAsync()
    {
        try
        {
            var userDataFolder = Path.Combine(TwinSeatPaths.RootDir, "webview2");
            var env = await CoreWebView2Environment.CreateAsync(userDataFolder: userDataFolder);
            await _webView.EnsureCoreWebView2Async(env);

            _webView.CoreWebView2.Settings.AreDefaultContextMenusEnabled = false;
            _webView.CoreWebView2.Settings.IsStatusBarEnabled = false;
            _webView.CoreWebView2.WebMessageReceived += OnWebMessageReceived;

            var html = LoadEmbeddedUiHtml();
            _webView.CoreWebView2.NavigateToString(html);
        }
        catch (Exception ex)
        {
            _lastError = $"WebView2 init failed: {ex.Message}";
            MessageBox.Show(
                $"Не удалось запустить WebView2 Runtime.\nУстанови Microsoft Edge WebView2 Runtime.\n\n{ex.Message}",
                "TwinSeat/02",
                MessageBoxButtons.OK,
                MessageBoxIcon.Warning);
        }
    }

    private async void OnWebMessageReceived(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        try
        {
            using var doc = JsonDocument.Parse(e.WebMessageAsJson);
            var root = doc.RootElement;
            var action = root.TryGetProperty("action", out var a) ? a.GetString() : null;

            switch (action)
            {
                case "ready":
                    await SendToUiAsync("init", new { config = _config, version = Program.CurrentVersion });
                    await PushStatusAsync();
                    break;

                case "saveTheme":
                    if (root.TryGetProperty("theme", out var themeEl))
                    {
                        var theme = themeEl.Deserialize<ThemeConfig>(JsonOpts);
                        if (theme is not null)
                        {
                            _config = _config with { Theme = theme };
                            await _configStore.SaveAsync(_config);
                        }
                    }
                    break;

                case "saveRepo":
                    if (root.TryGetProperty("repo", out var repoEl))
                    {
                        var slug = ConfigStore.NormalizeRepoSlug(repoEl.GetString());
                        _config = _config with { GitHubRepo = slug };
                        await _configStore.SaveAsync(_config);
                        await SendToastAsync(string.IsNullOrEmpty(slug) ? "REPO CLEARED" : $"REPO SAVED: {slug}");
                    }
                    break;

                case "setAutostart":
                    if (root.TryGetProperty("enabled", out var enEl))
                    {
                        var enabled = enEl.GetBoolean();
                        _config = _config with { AutostartEnabled = enabled };
                        AutostartHelper.SetEnabled(enabled, Environment.ProcessPath ?? Application.ExecutablePath);
                        await _configStore.SaveAsync(_config);
                        await SendToastAsync(enabled ? "AUTOSTART: ON" : "AUTOSTART: OFF");
                    }
                    break;

                case "restartSeat2":
                    await RestartSeat2Async();
                    break;

                case "startSeat2":
                    await StartSeat2Async();
                    break;

                case "rollbackDwm":
                    RollbackDwm();
                    break;

                case "regenShortcuts":
                    var scRes = _shortcutGenerator.GenerateAll(
                        _config.Profiles,
                        TwinSeatPaths.Seat2AppsShortcutDir,
                        TwinSeatPaths.ProfilesRootDir);
                    await SendToastAsync(scRes.IsSuccess ? $"SHORTCUTS CREATED: {scRes.Value}" : scRes.ErrorMessage!);
                    break;

                case "checkUpdates":
                    await CheckForUpdatesAsync(notifyUser: true);
                    break;

                case "applyUpdate":
                    await ApplyUpdateAsync();
                    break;

                case "copyAddress":
                    CopyMoonlightAddress();
                    break;
            }
        }
        catch (Exception ex)
        {
            _lastError = ex.Message;
            await SendToastAsync($"ERROR: {ex.Message}");
        }
    }

    private async Task StartSeat2Async()
    {
        if (_config.ApplyDwm60FpsTweak)
            _dwmTweaks.ApplyDwmFrameIntervalForFps(_config.TargetFps);

        var sessionRes = await _sessionManager.StartOrAttachSeat2Async();
        if (!sessionRes.IsSuccess)
        {
            _lastError = sessionRes.ErrorMessage;
            await SendToastAsync(sessionRes.ErrorMessage!);
            await PushStatusAsync();
            return;
        }

        _restartBackoff.Reset();
        _lastError = null;
        await SendToastAsync("SEAT_02 LAUNCHED");
        await PushStatusAsync();
    }

    private async Task RestartSeat2Async()
    {
        if (_pipeServer.IsConnected)
        {
            _pendingSeatRestart = true;
            await SendToastAsync("RESTARTING SUNSHINE SEAT_02...");
            return;
        }

        var delay = _restartBackoff.NextDelay();
        await _sessionManager.StopSeat2Async();
        if (delay.HasValue)
            await Task.Delay(TimeSpan.FromMilliseconds(Math.Min(delay.Value.TotalMilliseconds, 1500)));

        await StartSeat2Async();
    }

    private void RollbackDwm()
    {
        var res = _dwmTweaks.RestoreDwmFrameInterval();
        _ = SendToastAsync(res.IsSuccess ? "DWMFRAMEINTERVAL RESTORED" : res.ErrorMessage!);
        _ = PushStatusAsync();
    }

    private async Task CheckForUpdatesAsync(bool notifyUser)
    {
        if (string.IsNullOrWhiteSpace(_config.GitHubRepo))
        {
            if (notifyUser)
                await SendToastAsync("SET GITHUB REPO (owner/repo) FIRST");
            return;
        }

        var res = await _updater.CheckForUpdateAsync(_config.GitHubRepo, Program.CurrentVersion);
        if (!res.IsSuccess)
        {
            if (notifyUser)
                await SendToastAsync(res.ErrorMessage!);
            return;
        }

        _latestUpdate = res.Value;
        await SendToUiAsync("updateInfo", _latestUpdate);

        if (_latestUpdate!.UpdateAvailable)
        {
            _trayIcon.ShowBalloonTip(4000, "TwinSeat/02", $"Доступно обновление v{_latestUpdate.LatestVersion}", ToolTipIcon.Info);
            await SendToastAsync($"UPDATE AVAILABLE: v{_latestUpdate.LatestVersion}");
        }
        else if (notifyUser)
        {
            await SendToastAsync($"UP TO DATE: v{Program.CurrentVersion}");
        }

        await PushStatusAsync();
    }

    private async Task ApplyUpdateAsync()
    {
        if (_latestUpdate is not { UpdateAvailable: true })
        {
            await SendToastAsync("NO UPDATE READY");
            return;
        }

        await SendToastAsync($"DOWNLOADING v{_latestUpdate.LatestVersion}...");
        var dl = await _updater.DownloadAndVerifyAsync(_latestUpdate, TwinSeatPaths.UpdatesDir);
        if (!dl.IsSuccess)
        {
            await SendToastAsync(dl.ErrorMessage!);
            return;
        }

        var currentExe = Environment.ProcessPath ?? Application.ExecutablePath;
        var swap = GitHubReleaseUpdater.LaunchSelfSwapScript(
            dl.Value!,
            currentExe,
            Environment.ProcessId,
            TwinSeatPaths.UpdatesDir);

        if (!swap.IsSuccess)
        {
            await SendToastAsync(swap.ErrorMessage!);
            return;
        }

        await ExitAppAsync();
    }

    private void CopyMoonlightAddress()
    {
        var ip = _network.DetectTailscaleIpv4() ?? "127.0.0.1";
        var addr = $"{ip}:{_activePorts.HttpPort}";
        Clipboard.SetText(addr);
        _ = SendToastAsync($"COPIED: {addr}");
    }

    private async Task PushStatusAsync()
    {
        var gpu = await _telemetry.ReadGpuAsync();
        var snapshot = new RuntimeStatusSnapshot(
            AppVersion: Program.CurrentVersion,
            OsDescription: WindowsChildSessionManager.GetWindowsEditionSummary(),
            IsWindows11ProSupported: _sessionManager.IsChildSessionsSupported(),
            IsChildSessionEnabled: _sessionManager.IsChildSessionsEnabled(),
            IsSeat2Running: _sessionManager.FindActiveChildSessionId().HasValue,
            IsSunshineRunning: _seatSunshineReportedRunning || _sunshine.IsRunning,
            IsPipeConnected: _pipeServer.IsConnected,
            TailscaleIp: _network.DetectTailscaleIpv4(),
            ActiveBasePort: _activePorts.HttpPort,
            HasDwmBackup: _dwmTweaks.HasBackup(),
            Gpu: gpu,
            LatestAvailableVersion: _latestUpdate is { UpdateAvailable: true } ? _latestUpdate.LatestVersion : null,
            LastError: _lastError);

        await SendToUiAsync("status", snapshot);
    }

    private async Task SendToastAsync(string message) =>
        await SendToUiAsync("toast", new { message });

    private async Task SendToUiAsync(string type, object? payload)
    {
        if (IsDisposed || _webView.CoreWebView2 is null) return;
        try
        {
            var json = JsonSerializer.Serialize(new { type, payload }, JsonOpts);
            if (InvokeRequired)
                BeginInvoke(() => _webView.CoreWebView2?.PostWebMessageAsJson(json));
            else
                _webView.CoreWebView2.PostWebMessageAsJson(json);
        }
        catch
        {
            // Ignore shutdown races
        }
        await Task.CompletedTask;
    }

    private async Task SetUiPausedAsync(bool paused)
    {
        if (_webView.CoreWebView2 is null) return;
        try
        {
            await _webView.CoreWebView2.ExecuteScriptAsync($"window.__twinseatPaused = {(paused ? "true" : "false")};");
        }
        catch { }
    }

    private async void HideToTray()
    {
        Hide();
        await SetUiPausedAsync(true);
    }

    private async void ShowFromTray()
    {
        Show();
        WindowState = FormWindowState.Normal;
        Activate();
        await SetUiPausedAsync(false);
        await PushStatusAsync();
    }

    private async Task ExitAppAsync()
    {
        _allowExit = true;
        _statusTimer.Stop();
        _pipeServer.Dispose();
        await _sunshine.StopAsync();
        _trayIcon.Visible = false;
        _trayIcon.Dispose();
        _http.Dispose();
        Application.Exit();
    }

    private static string LoadEmbeddedUiHtml()
    {
        var asm = Assembly.GetExecutingAssembly();
        var resName = asm.GetManifestResourceNames()
            .FirstOrDefault(n => n.EndsWith("wwwroot.index.html", StringComparison.OrdinalIgnoreCase));

        if (resName is not null)
        {
            using var stream = asm.GetManifestResourceStream(resName);
            if (stream is not null)
            {
                using var reader = new StreamReader(stream);
                return reader.ReadToEnd();
            }
        }

        return "<!DOCTYPE html><html><body style='background:#111;color:#b5ff7c;font-family:monospace;padding:24px'>TwinSeat UI resource missing.</body></html>";
    }
}
