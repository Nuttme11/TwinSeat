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
/// Main Host-mode window: WinForms tray icon + embedded WebView2 hosting the live Pixel Brutalist UI.
/// Every button, badge, download, shortcut, firewall rule, and Child Session action executes real logic.
/// </summary>
public sealed class MainForm : Form, WindowsSystemTools.INetworkProbe
{
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly AppLogger _logger;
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
    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromMinutes(10) };
    private readonly GitHubReleaseUpdater _updater;
    private readonly SunshineDownloader _sunshineDownloader;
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
    private bool _pendingSeatStop;
    private bool _isDownloadingSunshine;

    public MainForm(bool startMinimized, AppLogger logger)
    {
        _logger = logger;
        _portAllocator = new PortAllocator(_network);
        _shortcutGenerator = new ShortcutGenerator(_isolationProvider);
        _updater = new GitHubReleaseUpdater(_http);
        _sunshineDownloader = new SunshineDownloader(_http);

        Text = $"TwinSeat/02 — v{Program.CurrentVersion}";
        Width = 1220;
        Height = 810;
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

    bool WindowsSystemTools.INetworkProbe.IsTcpPortFree(int port) => _network.IsPortAvailable(port);

    private NotifyIcon BuildTrayIcon()
    {
        var menu = new ContextMenuStrip();
        menu.Items.Add("Открыть панель TwinSeat", null, (_, _) => ShowFromTray());
        menu.Items.Add("Запустить Seat 2", null, async (_, _) => await StartSeat2Async());
        menu.Items.Add("Перезапустить Seat 2", null, async (_, _) => await RestartSeat2Async());
        menu.Items.Add("Остановить Seat 2", null, async (_, _) => await StopSeat2Async());
        menu.Items.Add("Скопировать адрес Moonlight", null, (_, _) => CopyMoonlightAddress());
        menu.Items.Add("Открыть Sunshine Web-UI", null, (_, _) => OpenSunshineWebUi());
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
        _logger.Info($"TwinSeat v{Program.CurrentVersion} started (elevated={WindowsSystemTools.IsElevated()}, os={WindowsChildSessionManager.GetWindowsEditionSummary()})");

        var portResult = _portAllocator.Allocate(_config.BasePort);
        if (portResult.IsSuccess)
            _activePorts = portResult.Value!;
        else
            SetError(portResult.ErrorMessage);

        _pipeServer.Start(cmd =>
        {
            if (cmd.StartsWith("HEARTBEAT|", StringComparison.OrdinalIgnoreCase))
            {
                var parts = cmd.Split('|');
                _seatSunshineReportedRunning = parts.Length >= 3 && bool.TryParse(parts[2], out var r) && r;
                if (_pendingSeatStop)
                {
                    _pendingSeatStop = false;
                    return Task.FromResult("STOP");
                }
                if (_pendingSeatRestart)
                {
                    _pendingSeatRestart = false;
                    return Task.FromResult("RESTART_SUNSHINE");
                }
                return Task.FromResult("OK");
            }
            return Task.FromResult("UNKNOWN");
        });

        _trayIcon.DoubleClick += (_, _) => ShowFromTray();

        await InitializeWebViewAsync();
        _statusTimer.Start();
        await PushStatusAsync();

        // Auto-start Seat 2 in background when already configured and ready
        if (_config.AutoStartSeat2OnLaunch && _config.WizardCompleted && IsSunshineInstalled() && _sessionManager.IsChildSessionsSupported())
        {
            _logger.Info("Auto-starting Seat 2 on launch...");
            _ = StartSeat2Async();
        }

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

            _webView.CoreWebView2.NavigateToString(LoadEmbeddedUiHtml());
        }
        catch (Exception ex)
        {
            SetError($"WebView2 init failed: {ex.Message}");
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
                        var res = WindowsSystemTools.SetElevatedAutostart(enabled, Environment.ProcessPath ?? Application.ExecutablePath);
                        await _configStore.SaveAsync(_config);
                        _logger.Info($"Autostart set to {enabled} (ok={res.IsSuccess})");
                        await SendToastAsync(res.IsSuccess ? (enabled ? "AUTOSTART: ON" : "AUTOSTART: OFF") : res.ErrorMessage!);
                    }
                    break;

                case "setTargetFps":
                    if (root.TryGetProperty("fps", out var fpsEl))
                    {
                        var fps = Math.Clamp(fpsEl.GetInt32(), 30, 120);
                        _config = _config with { TargetFps = fps };
                        await _configStore.SaveAsync(_config);
                        if (_config.ApplyDwm60FpsTweak && WindowsSystemTools.IsElevated())
                            _dwmTweaks.ApplyDwmFrameIntervalForFps(fps);
                        await SendToastAsync($"TARGET FPS: {fps}");
                        await PushStatusAsync();
                    }
                    break;

                case "saveProfileMode":
                    if (root.TryGetProperty("id", out var idEl) && root.TryGetProperty("mode", out var modeEl))
                    {
                        var id = idEl.GetString() ?? "";
                        if (Enum.TryParse<AppIsolationMode>(modeEl.GetString(), ignoreCase: true, out var mode))
                        {
                            var updated = _config.Profiles
                                .Select(p => p.Id == id ? p with { Mode = mode } : p)
                                .ToList();
                            _config = _config with { Profiles = updated };
                            await _configStore.SaveAsync(_config);
                            _logger.Info($"Profile '{id}' mode updated to {mode}");
                            await SendToastAsync($"SAVED: {id.ToUpperInvariant()} → {mode}");
                            await PushStatusAsync();
                        }
                    }
                    break;

                case "launchProfile":
                    if (root.TryGetProperty("id", out var lIdEl))
                    {
                        var id = lIdEl.GetString() ?? "";
                        var spec = _config.Profiles.FirstOrDefault(p => p.Id == id);
                        if (spec is not null)
                        {
                            var res = _isolationProvider.Launch(spec, TwinSeatPaths.ProfilesRootDir);
                            await SendToastAsync(res.IsSuccess ? $"LAUNCHED: {spec.DisplayName}" : res.ErrorMessage!);
                        }
                    }
                    break;

                case "downloadSunshine":
                    await DownloadSunshineAsync();
                    break;

                case "configureFirewall":
                    var fwRes = WindowsSystemTools.ConfigureFirewallRules(_activePorts);
                    _logger.Info($"Firewall configure: ok={fwRes.IsSuccess} {fwRes.ErrorMessage}");
                    await SendToastAsync(fwRes.IsSuccess ? "FIREWALL RULES APPLIED (LAN+TAILSCALE)" : fwRes.ErrorMessage!);
                    await PushStatusAsync();
                    break;

                case "restartAsAdmin":
                    var exe = Environment.ProcessPath ?? Application.ExecutablePath;
                    if (WindowsSystemTools.RestartAsAdministrator(exe))
                        await ExitAppAsync();
                    break;

                case "openSunshineUi":
                    OpenSunshineWebUi();
                    break;

                case "openLogsFolder":
                    WindowsSystemTools.OpenFolder(TwinSeatPaths.LogsDir);
                    break;

                case "openFolder":
                    if (root.TryGetProperty("path", out var pathEl) && !string.IsNullOrWhiteSpace(pathEl.GetString()))
                        WindowsSystemTools.OpenFolder(pathEl.GetString()!);
                    break;

                case "startSeat2":
                    await StartSeat2Async();
                    break;

                case "stopSeat2":
                    await StopSeat2Async();
                    break;

                case "restartSeat2":
                    await RestartSeat2Async();
                    break;

                case "rollbackDwm":
                    RollbackDwm();
                    break;

                case "regenShortcuts":
                    var scRes = _shortcutGenerator.GenerateAll(
                        _config.Profiles,
                        TwinSeatPaths.Seat2AppsShortcutDir,
                        TwinSeatPaths.ProfilesRootDir);
                    _logger.Info($"Shortcuts rebuilt: count={scRes.Value} err={scRes.ErrorMessage}");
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
            SetError(ex.Message);
            await SendToastAsync($"ERROR: {ex.Message}");
        }
    }

    private async Task DownloadSunshineAsync()
    {
        if (_isDownloadingSunshine) return;
        _isDownloadingSunshine = true;
        try
        {
            var destDir = SunshineHostManager.ResolveSunshineDir(_config);
            _logger.Info($"Downloading portable Sunshine to {destDir}...");
            var progress = new Progress<(int Percent, string Status)>(p =>
            {
                _ = SendToUiAsync("downloadProgress", new { percent = p.Percent, status = p.Status });
            });

            var res = await _sunshineDownloader.DownloadAndExtractPortableAsync(destDir, progress);
            if (res.IsSuccess)
            {
                await _sunshine.EnsureConfigAsync(_config, _activePorts, _network.DetectTailscaleIpv4());
                _logger.Info($"Sunshine ready at {res.Value}");
                await SendToastAsync("SUNSHINE INSTALLED & CONFIGURED!");
            }
            else
            {
                SetError(res.ErrorMessage);
                await SendToastAsync(res.ErrorMessage!);
            }
        }
        finally
        {
            _isDownloadingSunshine = false;
            await PushStatusAsync();
        }
    }

    private async Task StartSeat2Async()
    {
        if (!IsSunshineInstalled())
        {
            SetError("Portable Sunshine not installed yet. Click 'DOWNLOAD SUNSHINE' in Wizard or Overview.");
            await SendToastAsync("SUNSHINE NOT FOUND — DOWNLOADING...");
            await DownloadSunshineAsync();
            if (!IsSunshineInstalled())
                return;
        }

        if (_config.ApplyDwm60FpsTweak)
        {
            var dwmRes = _dwmTweaks.ApplyDwmFrameIntervalForFps(_config.TargetFps);
            if (!dwmRes.IsSuccess)
                _logger.Warn($"DWM tweak skipped: {dwmRes.ErrorMessage}");
        }

        if (_config.AutoConfigureFirewall && WindowsSystemTools.IsElevated() && !WindowsSystemTools.IsFirewallConfigured())
        {
            var fw = WindowsSystemTools.ConfigureFirewallRules(_activePorts);
            if (!fw.IsSuccess) _logger.Warn(fw.ErrorMessage!);
        }

        // Write conflict-free sunshine.conf before starting Seat 2
        var confRes = await _sunshine.EnsureConfigAsync(_config, _activePorts, _network.DetectTailscaleIpv4());
        if (!confRes.IsSuccess)
        {
            SetError(confRes.ErrorMessage);
            await SendToastAsync(confRes.ErrorMessage!);
            return;
        }

        var sessionRes = await _sessionManager.StartOrAttachSeat2Async();
        if (!sessionRes.IsSuccess)
        {
            SetError(sessionRes.ErrorMessage);
            await SendToastAsync(sessionRes.ErrorMessage!);
            await PushStatusAsync();
            return;
        }

        // Spawn TwinSeat.exe --seat inside the active Child Session so Sunshine runs on Seat 2's desktop
        var childId = _sessionManager.FindActiveChildSessionId();
        var exePath = Environment.ProcessPath ?? Application.ExecutablePath;
        if (childId.HasValue)
        {
            var spawnRes = _sessionManager.LaunchProcessInSession(childId.Value, exePath, "--seat");
            if (spawnRes.IsSuccess)
                _logger.Info($"Spawned Seat-agent inside Child Session #{childId.Value}");
            else
            {
                _logger.Warn($"Could not spawn Seat-agent via WTSQueryUserToken: {spawnRes.ErrorMessage}");
                SetError(spawnRes.ErrorMessage);
            }
        }
        else
        {
            _logger.Warn("Child Session ID not detected yet; run TwinSeat as Administrator on Windows 11 Pro.");
        }

        _config = _config with { WizardCompleted = true };
        await _configStore.SaveAsync(_config);

        _restartBackoff.Reset();
        _lastError = null;
        await SendToastAsync("SEAT_02 LAUNCHED");
        await PushStatusAsync();
    }

    private async Task StopSeat2Async()
    {
        if (_pipeServer.IsConnected)
            _pendingSeatStop = true;

        await Task.Delay(400);
        await _sessionManager.StopSeat2Async();
        await _sunshine.StopAsync();
        _seatSunshineReportedRunning = false;
        _logger.Info("Seat 2 stopped.");
        await SendToastAsync("SEAT_02 STOPPED");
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
        await StopSeat2Async();
        if (delay.HasValue)
            await Task.Delay(TimeSpan.FromMilliseconds(Math.Min(delay.Value.TotalMilliseconds, 1500)));

        await StartSeat2Async();
    }

    private void RollbackDwm()
    {
        var res = _dwmTweaks.RestoreDwmFrameInterval();
        _logger.Info($"DWM rollback: ok={res.IsSuccess} {res.ErrorMessage}");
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

    private void OpenSunshineWebUi()
    {
        var url = $"https://localhost:{_activePorts.WebUiPort}";
        WindowsSystemTools.OpenUrl(url);
    }

    private void CopyMoonlightAddress()
    {
        var ip = _network.DetectTailscaleIpv4() ?? "127.0.0.1";
        var addr = $"{ip}:{_activePorts.HttpPort}";
        Clipboard.SetText(addr);
        _ = SendToastAsync($"COPIED: {addr}");
    }

    private bool IsSunshineInstalled() =>
        File.Exists(Path.Combine(SunshineHostManager.ResolveSunshineDir(_config), "sunshine.exe"));

    private void SetError(string? message)
    {
        _lastError = message;
        if (!string.IsNullOrWhiteSpace(message))
            _logger.Error(message);
    }

    private async Task PushStatusAsync()
    {
        var gpu = await _telemetry.ReadGpuAsync();
        var childId = _sessionManager.FindActiveChildSessionId();
        var sunshineDir = SunshineHostManager.ResolveSunshineDir(_config);
        var profiles = _config.Profiles.Select(p =>
        {
            var resolved = CliProfileIsolationProvider.ResolveExecutablePath(p);
            return new ProfileRuntimeInfo(
                p.Id,
                p.DisplayName,
                p.Mode,
                p.ExecutableName,
                resolved,
                p.Mode == AppIsolationMode.NativeDirect || resolved is not null,
                _isolationProvider.BuildArguments(p, TwinSeatPaths.ProfilesRootDir));
        }).ToList();

        var snapshot = new RuntimeStatusSnapshot(
            AppVersion: Program.CurrentVersion,
            OsDescription: WindowsChildSessionManager.GetWindowsEditionSummary(),
            IsElevated: WindowsSystemTools.IsElevated(),
            IsWindows11ProSupported: _sessionManager.IsChildSessionsSupported(),
            IsChildSessionEnabled: _sessionManager.IsChildSessionsEnabled(),
            ChildSessionId: childId,
            IsSeat2Running: childId.HasValue,
            IsSunshineInstalled: File.Exists(Path.Combine(sunshineDir, "sunshine.exe")),
            SunshinePath: sunshineDir,
            IsSunshineRunning: _seatSunshineReportedRunning || _sunshine.IsRunning,
            IsApolloDetected: WindowsSystemTools.IsApolloOrMainSunshineDetected(this),
            IsPipeConnected: _pipeServer.IsConnected,
            IsFirewallConfigured: WindowsSystemTools.IsFirewallConfigured(),
            TailscaleIp: _network.DetectTailscaleIpv4(),
            ActiveBasePort: _activePorts.HttpPort,
            TargetFps: _config.TargetFps,
            HasDwmBackup: _dwmTweaks.HasBackup(),
            DwmIntervalMs: WindowsSystemTools.ReadCurrentDwmIntervalMs(),
            Gpu: gpu,
            LatestAvailableVersion: _latestUpdate is { UpdateAvailable: true } ? _latestUpdate.LatestVersion : null,
            LastError: _lastError,
            SharedFolders: CliProfileIsolationProvider.DiscoverSharedFolders(),
            Profiles: profiles,
            RecentLogs: _logger.GetRecentLines());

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
        catch { }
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
