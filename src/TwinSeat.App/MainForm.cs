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
/// Diagnostics run off the UI thread so startup is instant and the window never freezes.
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
    private readonly UacSecureDesktopGuard _secureDesktopGuard = new(TwinSeatPaths.SecureDesktopBackupPath);
    private readonly SteamPidGuard _steamPidGuard = new();
    private readonly NvidiaTelemetryProvider _telemetry = new();
    private readonly CliProfileIsolationProvider _isolationProvider = new();
    private readonly ShortcutGenerator _shortcutGenerator;
    private readonly NamedPipeControlServer _pipeServer = new();
    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromMinutes(10) };
    private readonly GitHubReleaseUpdater _updater;
    private readonly SunshineDownloader _sunshineDownloader;
    private readonly RestartBackoff _restartBackoff = new(maxRetries: 3, baseDelaySeconds: 3);

    private readonly WebView2 _webView = new() { Dock = DockStyle.Fill };
    private readonly Label _loadingLabel = new()
    {
        Dock = DockStyle.Fill,
        Text = "TWINSEAT/02 — ЗАГРУЗКА ИНТЕРФЕЙСА...",
        ForeColor = Color.FromArgb(181, 255, 124),
        BackColor = Color.FromArgb(17, 19, 19),
        TextAlign = ContentAlignment.MiddleCenter,
        Font = new Font("Consolas", 12, FontStyle.Bold)
    };
    private readonly NotifyIcon _trayIcon;
    private readonly ToolStripMenuItem _trayUpdateItem;
    private readonly System.Windows.Forms.Timer _statusTimer = new() { Interval = 3000 };
    private readonly System.Windows.Forms.Timer _updateTimer = new() { Interval = 30 * 60 * 1000 }; // every 30 min
    private readonly EventWaitHandle _showWindowEvent;
    private readonly CancellationTokenSource _cts = new();

    private AppConfig _config = new();
    private StreamingPortBlock _activePorts = new(PortAllocator.DefaultSeat2BasePort);
    private UpdateCheckResult? _latestUpdate;
    private string? _lastError;
    private string _cachedCpuName = "Detecting CPU...";
    private double _cachedRamGb;
    private string _cachedAudioName = "Default Audio";
    private bool _specsQueried;
    private bool _seatSunshineReportedRunning;
    private bool _allowExit;
    private bool _pendingSeatRestart;
    private bool _pendingSeatStop;
    private bool _isDownloadingSunshine;
    private bool _isPushingStatus;
    private bool _cachedFirewallOk;
    private DateTimeOffset _firewallCheckedAtUtc = DateTimeOffset.MinValue;
    private int? _cachedPrimaryHostPort;
    private DateTimeOffset _apolloCheckedAtUtc = DateTimeOffset.MinValue;
    private bool _isSeat1AudioMuted;

    public MainForm(bool startMinimized, AppLogger logger)
    {
        _logger = logger;
        _portAllocator = new PortAllocator(_network);
        _shortcutGenerator = new ShortcutGenerator(_isolationProvider);
        _updater = new GitHubReleaseUpdater(_http);
        _sunshineDownloader = new SunshineDownloader(_http);
        _showWindowEvent = new EventWaitHandle(false, EventResetMode.AutoReset, Program.ShowWindowEventName);

        Text = $"TwinSeat/02 — v{Program.CurrentVersion}";
        Width = 1220;
        Height = 810;
        MinimumSize = new Size(760, 520);
        BackColor = Color.FromArgb(17, 19, 19);
        StartPosition = FormStartPosition.CenterScreen;
        Icon = LoadAppIcon();

        Controls.Add(_webView);
        _webView.DefaultBackgroundColor = Color.FromArgb(17, 19, 19);
        _webView.Visible = true;

        _trayUpdateItem = new ToolStripMenuItem("Обновление доступно", null, async (_, _) => await ApplyUpdateAsync()) { Visible = false };
        _trayIcon = BuildTrayIcon();
        _statusTimer.Tick += async (_, _) =>
        {
            try { if (!IsDisposed && !Disposing && !_allowExit) await PushStatusAsync(); }
            catch (Exception ex) { _logger.Warn($"Status timer warning: {ex.Message}"); }
        };
        _updateTimer.Tick += async (_, _) =>
        {
            try { if (!IsDisposed && !Disposing && !_allowExit && _config.AutoCheckUpdates) await CheckForUpdatesAsync(notifyUser: false); }
            catch (Exception ex) { _logger.Warn($"Update timer warning: {ex.Message}"); }
        };

        StartShowWindowListener();

        Load += async (_, _) =>
        {
            try
            {
                if (startMinimized)
                    HideToTray();

                await InitializeAsync();
            }
            catch (Exception ex)
            {
                _logger.Error($"Form load error: {ex}");
            }
        };

        FormClosing += (_, e) =>
        {
            if (!_allowExit && e.CloseReason == CloseReason.UserClosing)
            {
                e.Cancel = true;
                HideToTray();
                return;
            }

            // Windows reboot / shutdown / exit: tear down background timers, pipe & RDP cleanly
            _allowExit = true;
            try { _cts.Cancel(); } catch { }
            try { _statusTimer.Stop(); } catch { }
            try { _updateTimer.Stop(); } catch { }
            try { _pipeServer.Dispose(); } catch { }
            try { _sessionManager.Dispose(); } catch { }
            try { _secureDesktopGuard.Restore(); } catch { }
            try { DisplayKeepAwake.Disable(); } catch { }
            try { _trayIcon.Visible = false; } catch { }
        };

        Resize += async (_, _) =>
        {
            try
            {
                if (IsDisposed || Disposing || _allowExit) return;
                if (WindowState == FormWindowState.Minimized)
                    await SetUiPausedAsync(true);
                else if (Visible)
                    await SetUiPausedAsync(false);
            }
            catch { }
        };
    }

    bool WindowsSystemTools.INetworkProbe.IsTcpPortFree(int port) => _network.IsPortAvailable(port);

    private void StartShowWindowListener()
    {
        var token = _cts.Token;
        Task.Run(() =>
        {
            try
            {
                while (!token.IsCancellationRequested)
                {
                    if (_showWindowEvent.WaitOne(500))
                    {
                        if (!IsDisposed && !Disposing && IsHandleCreated && !_allowExit)
                        {
                            try { BeginInvoke(ShowFromTray); } catch { }
                        }
                    }
                }
            }
            catch (ObjectDisposedException) { }
            catch (Exception ex) { _logger.Warn($"ShowWindow listener stopped: {ex.Message}"); }
        }, token);
    }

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
        menu.Items.Add(_trayUpdateItem);
        menu.Items.Add("Откатить твик DWM", null, (_, _) => RollbackDwm());
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Выход (остановить Seat 2)", null, async (_, _) => await ExitAppAsync());

        return new NotifyIcon
        {
            Text = "TwinSeat/02",
            Icon = Icon ?? SystemIcons.Application,
            ContextMenuStrip = menu,
            Visible = true
        };
    }

    private static Icon LoadAppIcon()
    {
        try
        {
            var asm = Assembly.GetExecutingAssembly();
            var resName = asm.GetManifestResourceNames()
                .FirstOrDefault(n => n.EndsWith("twinseat.ico", StringComparison.OrdinalIgnoreCase));
            if (resName is not null)
            {
                using var stream = asm.GetManifestResourceStream(resName);
                if (stream is not null) return new Icon(stream);
            }
        }
        catch { }
        return SystemIcons.Application;
    }

    private async Task InitializeAsync()
    {
        try
        {
            _config = await _configStore.LoadAsync();
            _logger.Info($"TwinSeat v{Program.CurrentVersion} started (elevated={WindowsSystemTools.IsElevated()}, os={WindowsChildSessionManager.GetWindowsEditionSummary()})");

            // Initialize WebView2 FIRST so UI appears immediately without waiting for netsh/nvidia-smi!
            await InitializeWebViewAsync();

            _trayIcon.DoubleClick += (_, _) => ShowFromTray();

            // Start pipe & background port check off UI thread — NEVER shift port away from a live Seat 2 instance!
            _ = Task.Run(async () =>
            {
                var livePort = await DetectLiveSeat2BasePortAsync();
                if (livePort.HasValue)
                {
                    _activePorts = new StreamingPortBlock(livePort.Value);
                    if (_config.BasePort != livePort.Value)
                    {
                        _config = _config with { BasePort = livePort.Value };
                        await _configStore.SaveAsync(_config);
                    }
                    _logger.Info($"Detected live Seat 2 Web UI on port {_activePorts.WebUiPort} — keeping BasePort {_activePorts.HttpPort}.");
                    return;
                }

                if (_config.LockPort)
                {
                    _activePorts = new StreamingPortBlock(_config.BasePort);
                    _logger.Info($"Port lock active — keeping fixed BasePort {_activePorts.HttpPort}.");
                    return;
                }

                var portResult = _portAllocator.Allocate(_config.BasePort);
                if (portResult.IsSuccess)
                    _activePorts = portResult.Value!;
                else
                    SetError(portResult.ErrorMessage);
            });

            _pipeServer.Start(cmd =>
            {
                if (cmd.StartsWith("HEARTBEAT|", StringComparison.OrdinalIgnoreCase))
                {
                    var parts = cmd.Split('|');
                    var payload = parts.Length >= 3 ? parts[2] : "False";
                    if (payload.StartsWith("ERR:", StringComparison.OrdinalIgnoreCase))
                    {
                        _seatSunshineReportedRunning = false;
                        SetError($"Sunshine inside Seat 2 failed: {payload[4..]}");
                    }
                    else
                    {
                        _seatSunshineReportedRunning = bool.TryParse(payload, out var r) && r;
                    }
                    if (_pendingSeatStop) { _pendingSeatStop = false; return Task.FromResult("STOP"); }
                    if (_pendingSeatRestart) { _pendingSeatRestart = false; return Task.FromResult("RESTART_SUNSHINE"); }
                    return Task.FromResult("OK");
                }
                return Task.FromResult("UNKNOWN");
            });

            _statusTimer.Start();
            _updateTimer.Start();
            _ = PushStatusAsync();

            if (_config.AutoStartSeat2OnLaunch && _config.WizardCompleted && IsSunshineInstalled() && _sessionManager.IsChildSessionsSupported())
            {
                _logger.Info("Auto-starting Seat 2 on launch...");
                _ = StartSeat2Async();
            }

            if (_config.AutoCheckUpdates && !string.IsNullOrWhiteSpace(_config.GitHubRepo))
                _ = CheckForUpdatesAsync(notifyUser: false);
        }
        catch (Exception ex)
        {
            SetError($"Startup error: {ex.Message}");
            _loadingLabel.Text = $"ОШИБКА ЗАПУСКА:\n{ex.Message}\n\nЛог: {_logger.LogFilePath}";
        }
    }

    private async Task InitializeWebViewAsync()
    {
        var foldersToTry = new[]
        {
            Path.Combine(TwinSeatPaths.RootDir, "webview2"),
            Path.Combine(Path.GetTempPath(), $"TwinSeat-WebView2-{Environment.UserName}")
        };

        Exception? lastEx = null;
        foreach (var folder in foldersToTry)
        {
            try
            {
                Directory.CreateDirectory(folder);
                var env = await CoreWebView2Environment.CreateAsync(userDataFolder: folder);
                await _webView.EnsureCoreWebView2Async(env);

                _webView.CoreWebView2.Settings.AreDefaultContextMenusEnabled = false;
                _webView.CoreWebView2.Settings.IsStatusBarEnabled = false;
                _webView.CoreWebView2.WebMessageReceived += OnWebMessageReceived;
                _webView.CoreWebView2.NavigationCompleted += (_, ev) =>
                {
                    _logger.Info($"WebView2 NavigationCompleted (ok={ev.IsSuccess}, err={ev.WebErrorStatus})");
                    if (!ev.IsSuccess)
                        _logger.Warn($"Navigation failed: {ev.WebErrorStatus}");
                };

                // Write embedded HTML to local file and navigate to file:// (more reliable than NavigateToString)
                var uiDir = Path.Combine(TwinSeatPaths.RootDir, "ui");
                Directory.CreateDirectory(uiDir);
                var uiFile = Path.Combine(uiDir, "index.html");
                await File.WriteAllTextAsync(uiFile, LoadEmbeddedUiHtml());
                _webView.CoreWebView2.Navigate(new Uri(uiFile).AbsoluteUri);
                _logger.Info($"WebView2 initialized (data={folder}, ui={uiFile})");
                return;
            }
            catch (Exception ex)
            {
                lastEx = ex;
                _logger.Warn($"WebView2 init attempt failed for '{folder}': {ex.Message}");
            }
        }

        SetError($"WebView2 init failed: {lastEx?.Message}");
        _loadingLabel.Text =
            $"Не удалось запустить Microsoft Edge WebView2 Runtime.\n" +
            $"Скачай и установи Evergreen Standalone Installer:\n" +
            $"https://developer.microsoft.com/microsoft-edge/webview2/\n\n" +
            $"Ошибка: {lastEx?.Message}";
        _loadingLabel.ForeColor = Color.FromArgb(255, 209, 102);
        if (!Controls.Contains(_loadingLabel)) Controls.Add(_loadingLabel);
        _loadingLabel.BringToFront();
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
                    _logger.Info("UI ready signal received.");
                    await SendToUiAsync("init", new { config = _config, version = Program.CurrentVersion });
                    _ = PushStatusAsync();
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
                        _ = PushStatusAsync();
                    }
                    break;

                case "saveProfileMode":
                    if (root.TryGetProperty("id", out var idEl) && root.TryGetProperty("mode", out var modeEl))
                    {
                        var id = idEl.GetString() ?? "";
                        if (Enum.TryParse<AppIsolationMode>(modeEl.GetString(), ignoreCase: true, out var mode))
                        {
                            var updated = _config.Profiles.Select(p => p.Id == id ? p with { Mode = mode } : p).ToList();
                            _config = _config with { Profiles = updated };
                            await _configStore.SaveAsync(_config);
                            _logger.Info($"Profile '{id}' mode updated to {mode}");
                            await SendToastAsync($"SAVED: {id.ToUpperInvariant()} → {mode}");
                            _ = PushStatusAsync();
                        }
                    }
                    break;

                case "launchProfile":
                    if (root.TryGetProperty("id", out var lIdEl))
                    {
                        var spec = _config.Profiles.FirstOrDefault(p => p.Id == lIdEl.GetString());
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
                    var fwRes = await Task.Run(() => WindowsSystemTools.ConfigureFirewallRules(_activePorts));
                    _firewallCheckedAtUtc = DateTimeOffset.MinValue;
                    _logger.Info($"Firewall configure: ok={fwRes.IsSuccess} {fwRes.ErrorMessage}");
                    await SendToastAsync(fwRes.IsSuccess ? "FIREWALL RULES APPLIED (LAN+TAILSCALE)" : fwRes.ErrorMessage!);
                    _ = PushStatusAsync();
                    break;

                case "restartAsAdmin":
                    var exe = Environment.ProcessPath ?? Application.ExecutablePath;
                    if (WindowsSystemTools.RestartAsAdministrator(exe))
                        await ExitAppAsync();
                    break;

                case "openSunshineUi":
                    await OpenSunshineWebUiAsync();
                    break;

                case "openPrimaryApolloUi":
                    if (_cachedPrimaryHostPort.HasValue)
                    {
                        var primaryWebPort = _cachedPrimaryHostPort.Value + 1;
                        var primaryHost = await FindReachableLocalWebUiHostAsync(primaryWebPort, 500) ?? "127.0.0.1";
                        var openRes = WindowsSystemTools.OpenUrl($"https://{primaryHost}:{primaryWebPort}");
                        if (!openRes.IsSuccess) await SendToastAsync(openRes.ErrorMessage!);
                    }
                    else
                        await SendToastAsync("PRIMARY APOLLO UI NOT DETECTED");
                    break;

                case "openLogsFolder":
                    WindowsSystemTools.OpenFolder(TwinSeatPaths.LogsDir);
                    break;

                case "openSunshineFolder":
                    WindowsSystemTools.OpenFolder(SunshineHostManager.ResolveSunshineDir(_config));
                    break;

                case "setBackendMode":
                    if (root.TryGetProperty("mode", out var bmEl) &&
                        Enum.TryParse<StreamingBackendMode>(bmEl.GetString(), ignoreCase: true, out var bm))
                    {
                        _config = _config with { BackendMode = bm };
                        await _configStore.SaveAsync(_config);
                        _logger.Info($"Streaming backend mode set to {bm}");
                        await SendToastAsync($"BACKEND: {bm}");
                        _ = PushStatusAsync();
                    }
                    break;

                case "browseBackendExe":
                    using (var dlg = new OpenFileDialog
                    {
                        Title = "Выбери apollo.exe или sunshine.exe для Seat 2",
                        Filter = "Streaming Host (*.exe)|*.exe|All files (*.*)|*.*"
                    })
                    {
                        if (dlg.ShowDialog(this) == DialogResult.OK)
                        {
                            _config = _config with
                            {
                                BackendMode = StreamingBackendMode.CustomExe,
                                CustomBackendExePath = dlg.FileName
                            };
                            await _configStore.SaveAsync(_config);
                            _logger.Info($"Custom backend exe set: {dlg.FileName}");
                            await SendToastAsync($"CUSTOM EXE: {Path.GetFileName(dlg.FileName)}");
                            _ = PushStatusAsync();
                        }
                    }
                    break;

                case "openTailscaleSite":
                    WindowsSystemTools.OpenUrl("https://tailscale.com/download/windows");
                    break;

                case "applyDwmTweak":
                    var dwmApplyRes = _dwmTweaks.ApplyDwmFrameIntervalForFps(_config.TargetFps);
                    _logger.Info($"DWM apply: ok={dwmApplyRes.IsSuccess} {dwmApplyRes.ErrorMessage}");
                    await SendToastAsync(dwmApplyRes.IsSuccess ? $"DWM APPLIED ({_config.TargetFps} FPS + BACKUP)" : dwmApplyRes.ErrorMessage!);
                    _ = PushStatusAsync();
                    break;

                case "refreshStatus":
                    _firewallCheckedAtUtc = DateTimeOffset.MinValue;
                    _apolloCheckedAtUtc = DateTimeOffset.MinValue;
                    _ = PushStatusAsync();
                    await SendToastAsync("STATUS REFRESHED");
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
                    var scRes = await Task.Run(() => _shortcutGenerator.GenerateAll(
                        _config.Profiles,
                        TwinSeatPaths.Seat2AppsShortcutDir,
                        TwinSeatPaths.ProfilesRootDir));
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

                case "getPortInfo":
                    await PushPortInfoAsync();
                    break;

                case "selectPort":
                    if (root.TryGetProperty("basePort", out var bpEl) && bpEl.TryGetInt32(out var chosenPort))
                        await SelectPortAsync(chosenPort);
                    break;

                case "clearPort":
                    if (root.TryGetProperty("port", out var cpEl) && cpEl.TryGetInt32(out var portToClear))
                        await ClearPortAsync(portToClear);
                    break;

                case "clearSeat2Ports":
                    await ClearSeat2PortsAsync();
                    break;

                case "setPortPrefs":
                    var lockPort = root.TryGetProperty("lockPort", out var lpEl) && lpEl.GetBoolean();
                    var autoOpen = root.TryGetProperty("autoOpenPinUi", out var aoEl) && aoEl.GetBoolean();
                    _config = _config with { LockPort = lockPort, AutoOpenPinUi = autoOpen };
                    await _configStore.SaveAsync(_config);
                    await SendToastAsync($"PREFS SAVED: LOCK={(lockPort ? "ON" : "OFF")} / AUTO-PIN={(autoOpen ? "ON" : "OFF")}");
                    await PushPortInfoAsync();
                    _ = PushStatusAsync();
                    break;

                case "resetPairing":
                    await ResetPairingAsync();
                    break;

                case "resetSunshinePassword":
                    await ResetSunshinePasswordAsync();
                    break;

                case "copyDiagnostics":
                    await CopyDiagnosticsAsync();
                    break;

                case "setAudioSink":
                    var sink = root.TryGetProperty("sink", out var sinkEl) ? (sinkEl.GetString() ?? "") : "";
                    _config = _config with { PreferredAudioSink = sink };
                    await _configStore.SaveAsync(_config);
                    await _sunshine.EnsureConfigAsync(_config, _activePorts, _network.DetectTailscaleIpv4());
                    _logger.Info($"PreferredAudioSink set to: {(string.IsNullOrWhiteSpace(sink) ? "AUTO (Remote Audio)" : sink)}");
                    await SendToastAsync(string.IsNullOrWhiteSpace(sink) ? "AUDIO_SINK: AUTO (REMOTE AUDIO)" : $"AUDIO_SINK: {sink} (ПЕРЕЗАПУСТИ SEAT_02)");
                    _ = PushStatusAsync();
                    break;

                case "setSecondSeatGuards":
                    var disableUac = root.TryGetProperty("disableSecureDesktop", out var duEl) && duEl.GetBoolean();
                    var keepAwake = root.TryGetProperty("keepDisplayAwake", out var kaEl) && kaEl.GetBoolean();
                    var guardSteam = root.TryGetProperty("guardSteamPid", out var gsEl) && gsEl.GetBoolean();
                    _config = _config with
                    {
                        DisableSecureDesktopPrompt = disableUac,
                        KeepDisplayAwake = keepAwake,
                        GuardSteamPid = guardSteam
                    };
                    await _configStore.SaveAsync(_config);
                    if (!disableUac) _secureDesktopGuard.Restore();
                    if (!keepAwake) DisplayKeepAwake.Disable();
                    if (!guardSteam) _steamPidGuard.Reset();
                    await SendToastAsync("ЗАЩИТЫ SECOND-SEAT СОХРАНЕНЫ");
                    _ = PushStatusAsync();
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
            _ = PushStatusAsync();
        }
    }

    private async Task EmitLaunchProgressAsync(int percent, string stage, string status = "running", string? detail = null)
    {
        _logger.Info($"[SEAT2 {percent}%] {stage}{(detail is null ? "" : $" — {detail}")}");
        await SendToUiAsync("launchProgress", new { percent, stage, status, detail });
    }

    private async Task StartSeat2Async()
    {
        _lastError = null;
        await EmitLaunchProgressAsync(5, "[1/7] Проверка ОС Windows 11 Pro и прав...");

        if (!_sessionManager.IsChildSessionsSupported())
        {
            var msg = "Нативные Child Sessions требуют Windows 11 Pro / Enterprise (Build 22000+). На текущей ОС запуск Seat 2 невозможен.";
            SetError(msg);
            await EmitLaunchProgressAsync(5, "Неподдерживаемая ОС", "error", msg);
            await PushStatusAsync();
            return;
        }

        await EmitLaunchProgressAsync(15, "[2/7] Проверка стрим-бэкенда Seat 2...");
        if (!IsSunshineInstalled())
        {
            if (_config.BackendMode == StreamingBackendMode.SunshinePortable)
            {
                await EmitLaunchProgressAsync(20, "[2/7] Portable Sunshine не найден — автоматическая загрузка...");
                await DownloadSunshineAsync();
            }
            if (!IsSunshineInstalled())
            {
                var err = _config.BackendMode == StreamingBackendMode.ExistingApollo
                    ? "Apollo не найден автоматически. Выбери CUSTOM .EXE или переключись на SUNSHINE (PORTABLE)."
                    : (_lastError ?? "Бэкенд не найден.");
                SetError(err);
                await EmitLaunchProgressAsync(20, "Бэкенд не найден", "error", err);
                return;
            }
        }

        await EmitLaunchProgressAsync(32, "[3/7] Подбор портов и генерация sunshine.conf...");
        if (!_seatSunshineReportedRunning && !await ProbeLocalWebUiAsync(_activePorts.WebUiPort, 200))
        {
            if (_config.LockPort)
            {
                _activePorts = new StreamingPortBlock(_config.BasePort);
                var freeCheck = _activePorts.AllTcpPorts.Concat(_activePorts.AllUdpPorts).All(_network.IsPortAvailable);
                if (!freeCheck)
                {
                    var lockMsg = $"Зафиксированный порт {_activePorts.HttpPort} занят. Нажми «ВЫБРАТЬ ПОРТ» или «ОЧИСТИТЬ ПОРТЫ».";
                    SetError(lockMsg);
                    await EmitLaunchProgressAsync(32, $"Порт {_activePorts.HttpPort} занят (LOCKED)", "error", lockMsg);
                    _ = PushStatusAsync();
                    return;
                }
            }
            else
            {
                var portRes = await Task.Run(() => _portAllocator.Allocate(_config.BasePort));
                if (portRes.IsSuccess)
                {
                    _activePorts = portRes.Value!;
                    if (_config.BasePort != _activePorts.HttpPort)
                    {
                        _config = _config with { BasePort = _activePorts.HttpPort };
                        await _configStore.SaveAsync(_config);
                    }
                }
            }
        }
        var confRes = await _sunshine.EnsureConfigAsync(_config, _activePorts, _network.DetectTailscaleIpv4());
        if (!confRes.IsSuccess)
        {
            SetError(confRes.ErrorMessage);
            await EmitLaunchProgressAsync(32, "Ошибка создания конфига Sunshine", "error", confRes.ErrorMessage);
            return;
        }

        await EmitLaunchProgressAsync(45, "[4/7] Настройка DWM (FPS), UAC, Keep-Awake и Firewall...");
        if (_config.ApplyDwm60FpsTweak)
        {
            var dwmRes = _dwmTweaks.ApplyDwmFrameIntervalForFps(_config.TargetFps);
            if (!dwmRes.IsSuccess) _logger.Warn($"DWM tweak skipped: {dwmRes.ErrorMessage}");
        }
        if (_config.DisableSecureDesktopPrompt && WindowsSystemTools.IsElevated())
        {
            var uacRes = _secureDesktopGuard.Apply();
            if (!uacRes.IsSuccess) _logger.Warn($"PromptOnSecureDesktop skipped: {uacRes.ErrorMessage}");
        }
        if (_config.KeepDisplayAwake)
            DisplayKeepAwake.Enable();
        if (_config.GuardSteamPid)
            _steamPidGuard.CaptureOrRestore();
        if (_config.AutoConfigureFirewall && WindowsSystemTools.IsElevated() && !WindowsSystemTools.IsFirewallConfigured())
        {
            var fw = await Task.Run(() => WindowsSystemTools.ConfigureFirewallRules(_activePorts));
            _firewallCheckedAtUtc = DateTimeOffset.MinValue;
            if (!fw.IsSuccess) _logger.Warn(fw.ErrorMessage!);
        }

        await EmitLaunchProgressAsync(58, "[5/7] Включение Child Sessions и регистрация авто-агента...");
        var exePath = Environment.ProcessPath ?? Application.ExecutablePath;
        WindowsChildSessionManager.EnsureAutoSeatStartupLauncher(exePath);

        await EmitLaunchProgressAsync(70, "[6/7] Подключение к рабочему столу Seat 2 (MsTscAx)...");
        var sessionRes = await _sessionManager.StartOrAttachSeat2Async(msg =>
        {
            _ = EmitLaunchProgressAsync(76, "[6/7] Child Session", "running", msg);
        });
        if (!sessionRes.IsSuccess)
        {
            SetError(sessionRes.ErrorMessage);
            await EmitLaunchProgressAsync(70, "Не удалось поднять Child Session", "error", sessionRes.ErrorMessage);
            _ = PushStatusAsync();
            return;
        }

        await EmitLaunchProgressAsync(86, "[7/7] Запуск Sunshine внутри Seat 2...");
        var childId = _sessionManager.FindActiveChildSessionId();
        if (childId.HasValue)
        {
            var spawnRes = _sessionManager.TryLaunchProcessInSession(childId.Value, exePath, $"--seat --port {_activePorts.HttpPort}");
            if (spawnRes.IsSuccess)
                _logger.Info($"Spawned Seat-agent directly via CreateProcessAsUserW in session #{childId.Value} (port {_activePorts.HttpPort})");
            else
                _logger.Info($"Using Startup auto-seat launcher for session #{childId.Value}: {spawnRes.ErrorMessage}");
        }

        // Wait up to 12 seconds for Seat-agent heartbeat + Web-UI live!
        for (var i = 0; i < 12; i++)
        {
            var webHost = await FindReachableLocalWebUiHostAsync(_activePorts.WebUiPort, 350);
            if (_seatSunshineReportedRunning || webHost is not null)
            {
                _config = _config with { WizardCompleted = true };
                await _configStore.SaveAsync(_config);
                _restartBackoff.Reset();
                var ip = _network.DetectTailscaleIpv4() ?? _network.DetectLocalLanIpv4() ?? "localhost";
                await EmitLaunchProgressAsync(100, $"SEAT_02 ГОТОВА // {ip}:{_activePorts.HttpPort}", "done",
                    webHost is not null
                        ? $"PIN UI LIVE (https://{webHost}:{_activePorts.WebUiPort}) — можно привязывать Moonlight!"
                        : "Агент ответил, PIN UI поднимается...");
                if (_config.AutoOpenPinUi && webHost is not null)
                    WindowsSystemTools.OpenUrl($"https://{webHost}:{_activePorts.WebUiPort}");
                _ = PushStatusAsync();
                return;
            }
            if (!string.IsNullOrWhiteSpace(_lastError) && _lastError.Contains("Sunshine inside Seat 2 failed", StringComparison.OrdinalIgnoreCase))
            {
                await EmitLaunchProgressAsync(90, "Ошибка запуска Sunshine внутри Seat 2", "error", _lastError);
                _ = PushStatusAsync();
                return;
            }

            await EmitLaunchProgressAsync(86 + i, $"[7/7] Ожидание ответа от Sunshine в Seat 2 ({i + 1}/12с)...");
            await Task.Delay(1000);
        }

        _config = _config with { WizardCompleted = true };
        await _configStore.SaveAsync(_config);
        _restartBackoff.Reset();
        await EmitLaunchProgressAsync(
            98,
            "Child Session активна, но агент ещё подключается",
            "done",
            "Проверь вкладку [06] ЛОГИ или нажми PIN UI через пару секунд. Если Windows запросит подтверждение — открой Seat 2.");
        _ = PushStatusAsync();
    }

    private async Task StopSeat2Async()
    {
        if (_pipeServer.IsConnected) _pendingSeatStop = true;
        await Task.Delay(400);
        await _sessionManager.StopSeat2Async();
        await _sunshine.StopAsync();
        _secureDesktopGuard.Restore();
        DisplayKeepAwake.Disable();
        _steamPidGuard.Reset();
        _seatSunshineReportedRunning = false;
        _logger.Info("Seat 2 stopped.");
        await SendToastAsync("SEAT_02 STOPPED");
        _ = PushStatusAsync();
    }

    private async Task RestartSeat2Async()
    {
        if (_pipeServer.IsConnected) { _pendingSeatRestart = true; await SendToastAsync("RESTARTING SUNSHINE SEAT_02..."); return; }
        var delay = _restartBackoff.NextDelay();
        await StopSeat2Async();
        if (delay.HasValue) await Task.Delay(TimeSpan.FromMilliseconds(Math.Min(delay.Value.TotalMilliseconds, 1500)));
        await StartSeat2Async();
    }

    private void RollbackDwm()
    {
        var res = _dwmTweaks.RestoreDwmFrameInterval();
        var uacRes = _secureDesktopGuard.Restore();
        DisplayKeepAwake.Disable();
        _logger.Info($"DWM/UAC rollback: dwm={res.IsSuccess} uac={uacRes.IsSuccess} {res.ErrorMessage}");
        _ = SendToastAsync(res.IsSuccess ? "DWM И UAC ВОССТАНОВЛЕНЫ" : res.ErrorMessage!);
        _ = PushStatusAsync();
    }

    private async Task CheckForUpdatesAsync(bool notifyUser)
    {
        if (string.IsNullOrWhiteSpace(_config.GitHubRepo))
        {
            if (notifyUser) await SendToastAsync("SET GITHUB REPO (owner/repo) FIRST");
            return;
        }

        var res = await _updater.CheckForUpdateAsync(_config.GitHubRepo, Program.CurrentVersion);
        if (!res.IsSuccess) { if (notifyUser) await SendToastAsync(res.ErrorMessage!); return; }

        _latestUpdate = res.Value;
        await SendToUiAsync("updateInfo", _latestUpdate);

        if (_latestUpdate!.UpdateAvailable)
        {
            _trayUpdateItem.Text = $"Обновить до v{_latestUpdate.LatestVersion}";
            _trayUpdateItem.Visible = true;
            _trayIcon.ShowBalloonTip(5000, "TwinSeat/02", $"Доступно обновление v{_latestUpdate.LatestVersion} — нажми «Обновить»", ToolTipIcon.Info);
            await SendToastAsync($"UPDATE AVAILABLE: v{_latestUpdate.LatestVersion}");
        }
        else if (notifyUser)
        {
            _trayUpdateItem.Visible = false;
            await SendToastAsync($"UP TO DATE: v{Program.CurrentVersion}");
        }
    }

    private async Task ApplyUpdateAsync()
    {
        if (_latestUpdate is not { UpdateAvailable: true }) { await SendToastAsync("NO UPDATE READY"); return; }
        await SendToastAsync($"DOWNLOADING v{_latestUpdate.LatestVersion}...");
        var dl = await _updater.DownloadAndVerifyAsync(_latestUpdate, TwinSeatPaths.UpdatesDir);
        if (!dl.IsSuccess) { await SendToastAsync(dl.ErrorMessage!); return; }
        var swap = GitHubReleaseUpdater.LaunchSelfSwapScript(dl.Value!, Environment.ProcessPath ?? Application.ExecutablePath, Environment.ProcessId, TwinSeatPaths.UpdatesDir);
        if (!swap.IsSuccess) { await SendToastAsync(swap.ErrorMessage!); return; }
        await ExitAppAsync();
    }

    private async Task OpenSunshineWebUiAsync()
    {
        var port = _activePorts.WebUiPort;
        var host = await FindReachableLocalWebUiHostAsync(port, 800);

        // Self-heal if Seat 2 is actually alive on config.BasePort or sunshine.conf's port
        if (host is null)
        {
            var liveBase = await DetectLiveSeat2BasePortAsync();
            if (liveBase.HasValue)
            {
                _activePorts = new StreamingPortBlock(liveBase.Value);
                port = _activePorts.WebUiPort;
                if (_config.BasePort != liveBase.Value)
                {
                    _config = _config with { BasePort = liveBase.Value };
                    await _configStore.SaveAsync(_config);
                }
                host = await FindReachableLocalWebUiHostAsync(port, 500) ?? "127.0.0.1";
                _logger.Info($"PIN UI self-healed to live Seat 2 port {port} ({host}).");
            }
        }

        if (host is null)
        {
            _logger.Warn($"PIN UI port {port} is not listening yet. Checking Seat 2 backend...");
            await SendToastAsync($"ПОРТ :{port} ЕЩЁ НЕ ОТВЕЧАЕТ — ПРОВЕРЯЮ БЭКЕНД...");
            for (var i = 0; i < 3; i++)
            {
                await Task.Delay(700);
                host = await FindReachableLocalWebUiHostAsync(port, 700);
                if (host is not null) break;
            }
        }

        if (host is not null)
        {
            var url = $"https://{host}:{port}";
            _logger.Info($"Opening PIN UI: {url}");
            var openRes = WindowsSystemTools.OpenUrl(url);
            if (!openRes.IsSuccess)
            {
                SetError(openRes.ErrorMessage);
                await SendToastAsync(openRes.ErrorMessage!);
            }
            return;
        }

        var tail = ReadSunshineLogTail(4);
        var reason = !IsSunshineInstalled()
            ? "Бэкенд (Sunshine/Apollo) не установлен. Нажми «СКАЧАТЬ SUNSHINE» или выбери установленный Apollo."
            : string.IsNullOrWhiteSpace(tail)
                ? $"Sunshine/Apollo ещё не слушает порт {port}. Нажми {{ START SEAT_2 }} и дождись 100% (проверь [06] ЛОГИ)."
                : $"Порт {port} недоступен. Лог: {tail}";

        SetError(reason);
        await SendToastAsync($"WEB-UI :{port} НЕ ЗАПУЩЕН — СМ. ОШИБКУ/ЛОГИ");
        _ = PushStatusAsync();
    }

    private async Task<int?> DetectLiveSeat2BasePortAsync()
    {
        var candidates = new HashSet<int> { _activePorts.HttpPort, _config.BasePort };
        var confPort = ReadBasePortFromSunshineConf(SunshineHostManager.ResolveSunshineDir(_config));
        if (confPort.HasValue) candidates.Add(confPort.Value);

        foreach (var basePort in candidates)
        {
            if (basePort is < 1024 or > 65000) continue;
            if (await ProbeLocalWebUiAsync(basePort + 1, 250).ConfigureAwait(false))
                return basePort;
        }
        return null;
    }

    private static int? ReadBasePortFromSunshineConf(string sunshineDir)
    {
        try
        {
            var confPath = Path.Combine(sunshineDir, "sunshine.conf");
            if (!File.Exists(confPath)) return null;
            foreach (var raw in File.ReadLines(confPath))
            {
                var line = raw.Trim();
                if (!line.StartsWith("port", StringComparison.OrdinalIgnoreCase)) continue;
                var idx = line.IndexOf('=');
                if (idx < 0) continue;
                var key = line[..idx].Trim();
                if (!key.Equals("port", StringComparison.OrdinalIgnoreCase)) continue;
                if (int.TryParse(line[(idx + 1)..].Trim(), out var p) && p is >= 1024 and <= 65000)
                    return p;
            }
        }
        catch { }
        return null;
    }

    private static async Task<string?> FindReachableLocalWebUiHostAsync(int port, int timeoutMs)
    {
        if (await ProbeTcpPortAsync("127.0.0.1", port, timeoutMs).ConfigureAwait(false))
            return "127.0.0.1";
        if (await ProbeTcpPortAsync("::1", port, timeoutMs).ConfigureAwait(false))
            return "[::1]";
        return null;
    }

    private static async Task<bool> ProbeLocalWebUiAsync(int port, int timeoutMs) =>
        await FindReachableLocalWebUiHostAsync(port, timeoutMs).ConfigureAwait(false) is not null;

    private static async Task<bool> ProbeTcpPortAsync(string host, int port, int timeoutMs)
    {
        try
        {
            using var client = new System.Net.Sockets.TcpClient();
            using var cts = new CancellationTokenSource(timeoutMs);
            await client.ConnectAsync(host, port, cts.Token).ConfigureAwait(false);
            return client.Connected;
        }
        catch
        {
            return false;
        }
    }

    private string ReadSunshineLogTail(int maxLines)
    {
        var candidates = new[]
        {
            Path.Combine(SunshineHostManager.ResolveSunshineDir(_config), "sunshine.log"),
            Path.Combine(TwinSeatPaths.LogsDir, "sunshine-seat2.log")
        };

        foreach (var path in candidates)
        {
            try
            {
                if (!File.Exists(path)) continue;
                var lines = File.ReadAllLines(path);
                if (lines.Length > 0)
                    return string.Join(" | ", lines.TakeLast(maxLines));
            }
            catch { }
        }
        return "";
    }

    private void OpenSunshineWebUi() => _ = OpenSunshineWebUiAsync();

    private async Task PushPortInfoAsync()
    {
        var payload = await Task.Run(() =>
        {
            var candidates = _portAllocator.ListCandidates(_activePorts.HttpPort, count: 8);
            var entries = WindowsPortManager.InspectPorts(_activePorts, _cachedPrimaryHostPort);
            return new
            {
                activeBasePort = _activePorts.HttpPort,
                primaryHostPort = _cachedPrimaryHostPort,
                lockPort = _config.LockPort,
                autoOpenPinUi = _config.AutoOpenPinUi,
                candidates,
                entries
            };
        });
        await SendToUiAsync("portInfo", payload);
    }

    private async Task SelectPortAsync(int basePort)
    {
        if (basePort is < 1024 or > 65000)
        {
            await SendToastAsync("НЕВЕРНЫЙ ПОРТ (ДОПУСТИМО 1024–65000)");
            return;
        }
        if (Math.Abs(basePort - PortAllocator.ApolloDefaultBasePort) < 50)
        {
            await SendToastAsync("ЭТОТ ПОРТ ПЕРЕСЕКАЕТСЯ С APOLLO (:47989) — ВЫБЕРИ ДРУГОЙ");
            return;
        }

        _activePorts = new StreamingPortBlock(basePort);
        _config = _config with { BasePort = basePort, LockPort = true };
        await _configStore.SaveAsync(_config);
        await _sunshine.EnsureConfigAsync(_config, _activePorts, _network.DetectTailscaleIpv4());

        if (_config.AutoConfigureFirewall && WindowsSystemTools.IsElevated())
        {
            await Task.Run(() => WindowsSystemTools.ConfigureFirewallRules(_activePorts));
            _firewallCheckedAtUtc = DateTimeOffset.MinValue;
        }

        _logger.Info($"User selected fixed BasePort {basePort} (WebUI={_activePorts.WebUiPort}, LockPort=true).");
        await SendToastAsync($"ПОРТ ЗАФИКСИРОВАН: {basePort} (PIN UI: {_activePorts.WebUiPort}). ПЕРЕЗАПУСТИ SEAT_02!");
        await PushPortInfoAsync();
        _ = PushStatusAsync();
    }

    private async Task ClearPortAsync(int port)
    {
        var res = await Task.Run(() => WindowsPortManager.FreePort(port, _activePorts, _cachedPrimaryHostPort));
        _logger.Info($"ClearPort({port}): ok={res.IsSuccess} {res.ErrorMessage}");
        await SendToastAsync(res.IsSuccess ? $"ПОРТ :{port} ОСВОБОЖДЁН" : res.ErrorMessage!);
        await PushPortInfoAsync();
        _ = PushStatusAsync();
    }

    private async Task ClearSeat2PortsAsync()
    {
        var res = await Task.Run(() => WindowsPortManager.FreeSeat2Block(_activePorts, _cachedPrimaryHostPort));
        _logger.Info($"ClearSeat2Ports: ok={res.IsSuccess} count={res.Value} {res.ErrorMessage}");
        await SendToastAsync(res.IsSuccess
            ? (res.Value > 0 ? $"ЗАВЕРШЕНО ПРОЦЕССОВ: {res.Value} — ПОРТЫ SEAT_02 СВОБОДНЫ" : "ЗАВИСШИХ ПРОЦЕССОВ SEAT_02 НЕ НАЙДЕНО")
            : res.ErrorMessage!);
        await PushPortInfoAsync();
        _ = PushStatusAsync();
    }

    private async Task ResetPairingAsync()
    {
        try
        {
            var dir = SunshineHostManager.ResolveSunshineDir(_config);
            var statePath = Path.Combine(dir, "sunshine_state.json");
            if (File.Exists(statePath))
            {
                File.Delete(statePath);
                _logger.Info($"Deleted {statePath} to clear Moonlight 401/409 pairing state.");
            }
            await SendToastAsync("ПРИВЯЗКА СБРОШЕНА — ПЕРЕЗАПУСКАЮ SEAT_02...");
            await RestartSeat2Async();
        }
        catch (Exception ex)
        {
            SetError($"Ошибка сброса привязки: {ex.Message}");
            await SendToastAsync(ex.Message);
        }
    }

    private async Task ResetSunshinePasswordAsync()
    {
        try
        {
            var res = SunshineHostManager.ResetWebUiCredentials(_config);
            if (!res.IsSuccess)
            {
                SetError(res.ErrorMessage);
                await SendToastAsync(res.ErrorMessage!);
                return;
            }

            _logger.Info($"Seat 2 Sunshine/Apollo Web-UI credentials reset (cleared={res.Value}). Moonlight pairings preserved.");
            await SendToastAsync("ПАРОЛЬ СБРОШЕН — ПЕРЕЗАПУСКАЮ SEAT_02 И ОТКРЫВАЮ PIN UI...");

            // Remember to open PIN UI automatically right after restart so user creates a new password
            var prevAuto = _config.AutoOpenPinUi;
            _config = _config with { AutoOpenPinUi = true };
            await RestartSeat2Async();
            _config = _config with { AutoOpenPinUi = prevAuto };
        }
        catch (Exception ex)
        {
            SetError($"Ошибка восстановления пароля: {ex.Message}");
            await SendToastAsync(ex.Message);
        }
    }

    private async Task CopyDiagnosticsAsync()
    {
        try
        {
            var sb = new System.Text.StringBuilder();
            sb.AppendLine($"# TwinSeat Diagnostics v{Program.CurrentVersion}");
            sb.AppendLine($"OS: {WindowsChildSessionManager.GetWindowsEditionSummary()}");
            sb.AppendLine($"Elevated: {WindowsSystemTools.IsElevated()}");
            sb.AppendLine($"Backend: {_config.BackendMode} ({SunshineHostManager.ResolveBackendExePath(_config) ?? "missing"})");
            sb.AppendLine($"Ports: Base={_activePorts.HttpPort} (Lock={_config.LockPort}), WebUI={_activePorts.WebUiPort}, PrimaryHost={_cachedPrimaryHostPort?.ToString() ?? "none"}");
            sb.AppendLine($"Tailscale={_network.DetectTailscaleIpv4() ?? "none"}, LAN={_network.DetectLocalLanIpv4() ?? "none"}");
            sb.AppendLine($"ChildSession={_sessionManager.FindActiveChildSessionId()?.ToString() ?? "none"}, AudioMuted={_isSeat1AudioMuted}");
            sb.AppendLine();
            sb.AppendLine("## Port Table");
            foreach (var e in WindowsPortManager.InspectPorts(_activePorts, _cachedPrimaryHostPort))
                sb.AppendLine($"- {e.Protocol} {e.Port} [{e.Category}] {(e.IsBusy ? $"BUSY ({e.ProcessName} PID={e.Pid})" : "FREE")} — {e.Purpose}");
            sb.AppendLine();
            sb.AppendLine("## twinseat.log (tail)");
            foreach (var line in _logger.GetRecentLines().TakeLast(25))
                sb.AppendLine(line);
            var sunTail = ReadSunshineLogTail(15);
            if (!string.IsNullOrWhiteSpace(sunTail))
            {
                sb.AppendLine();
                sb.AppendLine("## sunshine log (tail)");
                sb.AppendLine(sunTail);
            }
            Clipboard.SetText(sb.ToString());
            await SendToastAsync("ДИАГНОСТИКА СКОПИРОВАНА В БУФЕР ОБМЕНА");
        }
        catch (Exception ex)
        {
            await SendToastAsync($"ОШИБКА КОПИРОВАНИЯ: {ex.Message}");
        }
    }

    private void CopyMoonlightAddress()
    {
        var ip = _network.DetectTailscaleIpv4() ?? _network.DetectLocalLanIpv4() ?? "localhost";
        var addr = $"{ip}:{_activePorts.HttpPort}";
        Clipboard.SetText(addr);
        _ = SendToastAsync($"COPIED: {addr}");
    }

    private bool IsSunshineInstalled() =>
        SunshineHostManager.ResolveBackendExePath(_config) is not null;

    private void SetError(string? message)
    {
        _lastError = message;
        if (!string.IsNullOrWhiteSpace(message)) _logger.Error(message);
    }

    private async Task PushStatusAsync()
    {
        if (_isPushingStatus || IsDisposed) return;
        _isPushingStatus = true;
        try
        {
            // Run ALL slow OS probes off the UI thread so the window stays silky smooth!
            var snapshot = await Task.Run(async () =>
            {
                var gpu = await _telemetry.ReadGpuAsync();
                var now = DateTimeOffset.UtcNow;

                if (!_specsQueried)
                {
                    _specsQueried = true;
                    var specs = WindowsSystemTools.DetectHostSpecs();
                    _cachedCpuName = specs.CpuName;
                    _cachedRamGb = specs.TotalRamGb;
                    _cachedAudioName = specs.AudioDevice;
                }

                if (now - _firewallCheckedAtUtc > TimeSpan.FromSeconds(30))
                {
                    _cachedFirewallOk = WindowsSystemTools.IsFirewallConfigured();
                    _firewallCheckedAtUtc = now;
                }
                if (now - _apolloCheckedAtUtc > TimeSpan.FromSeconds(15))
                {
                    _cachedPrimaryHostPort = WindowsSystemTools.DetectPrimaryHostPort(this);
                    _apolloCheckedAtUtc = now;
                }

                var childId = _sessionManager.FindActiveChildSessionId();
                // Keep TwinSeat's own in-process MsTscAx audio session muted on Seat 1 so Seat 2 sound
                // plays ONLY in Moonlight (via Seat 2's isolated Remote Audio endpoint), never Seat 1 speakers.
                if (childId.HasValue)
                {
                    _isSeat1AudioMuted = ProcessAudioMuter.MuteCurrentProcessAudioSessions(mute: true) > 0;
                    if (_config.KeepDisplayAwake && !DisplayKeepAwake.IsActive)
                        DisplayKeepAwake.Enable();
                    if (_config.GuardSteamPid)
                        _steamPidGuard.CaptureOrRestore();
                }
                else
                {
                    _isSeat1AudioMuted = false;
                }
                var sunshineDir = SunshineHostManager.ResolveSunshineDir(_config);
                var detectedApolloExe = SunshineHostManager.DetectInstalledApolloExePath();
                var activeBackendExe = SunshineHostManager.ResolveBackendExePath(_config);
                var profiles = _config.Profiles.Select(p =>
                {
                    var resolved = CliProfileIsolationProvider.ResolveExecutablePath(p);
                    return new ProfileRuntimeInfo(
                        p.Id, p.DisplayName, p.Mode, p.ExecutableName, resolved,
                        p.Mode == AppIsolationMode.NativeDirect || resolved is not null,
                        _isolationProvider.BuildArguments(p, TwinSeatPaths.ProfilesRootDir));
                }).ToList();

                var webUiReachable = await ProbeLocalWebUiAsync(_activePorts.WebUiPort, 250);
                return new RuntimeStatusSnapshot(
                    AppVersion: Program.CurrentVersion,
                    OsDescription: WindowsChildSessionManager.GetWindowsEditionSummary(),
                    CpuName: _cachedCpuName,
                    TotalRamGb: _cachedRamGb,
                    DefaultAudioDevice: _cachedAudioName,
                    IsElevated: WindowsSystemTools.IsElevated(),
                    IsWindows11ProSupported: _sessionManager.IsChildSessionsSupported(),
                    IsChildSessionEnabled: _sessionManager.IsChildSessionsEnabled(),
                    ChildSessionId: childId,
                    IsSeat2Running: childId.HasValue,
                    IsSeat1AudioMuted: _isSeat1AudioMuted,
                    IsSunshineInstalled: activeBackendExe is not null,
                    SunshinePath: sunshineDir,
                    BackendMode: _config.BackendMode,
                    DetectedApolloExePath: detectedApolloExe,
                    ActiveBackendExePath: activeBackendExe,
                    IsSunshineRunning: _seatSunshineReportedRunning || _sunshine.IsRunning || webUiReachable,
                    IsWebUiReachable: webUiReachable,
                    IsApolloDetected: _cachedPrimaryHostPort.HasValue,
                    PrimaryHostPort: _cachedPrimaryHostPort,
                    IsPipeConnected: _pipeServer.IsConnected,
                    IsFirewallConfigured: _cachedFirewallOk,
                    TailscaleIp: _network.DetectTailscaleIpv4(),
                    LocalLanIp: _network.DetectLocalLanIpv4(),
                    ActiveBasePort: _activePorts.HttpPort,
                    LockPort: _config.LockPort,
                    AutoOpenPinUi: _config.AutoOpenPinUi,
                    HttpsPort: _activePorts.HttpsPort,
                    WebUiPort: _activePorts.WebUiPort,
                    RtspPort: _activePorts.RtspPort,
                    VideoUdpPort: _activePorts.VideoUdpPort,
                    ControlUdpPort: _activePorts.ControlUdpPort,
                    AudioUdpPort: _activePorts.AudioUdpPort,
                    TargetFps: _config.TargetFps,
                    HasDwmBackup: _dwmTweaks.HasBackup(),
                    DwmIntervalMs: WindowsSystemTools.ReadCurrentDwmIntervalMs(),
                    HasSecureDesktopBackup: _secureDesktopGuard.HasBackup(),
                    IsKeepAwakeActive: DisplayKeepAwake.IsActive,
                    IsSteamPidGuardActive: _steamPidGuard.IsProtecting,
                    PreferredAudioSink: _config.PreferredAudioSink,
                    PlaybackDevices: ProcessAudioMuter.ListActivePlaybackDeviceNames(),
                    Gpu: gpu,
                    LatestAvailableVersion: _latestUpdate is { UpdateAvailable: true } ? _latestUpdate.LatestVersion : null,
                    LastError: _lastError,
                    SharedFolders: CliProfileIsolationProvider.DiscoverSharedFolders(),
                    Profiles: profiles,
                    RecentLogs: _logger.GetRecentLines());
            });

            await SendToUiAsync("status", snapshot);
        }
        catch (Exception ex)
        {
            _logger.Warn($"PushStatusAsync error: {ex.Message}");
        }
        finally
        {
            _isPushingStatus = false;
        }
    }

    private Task SendToastAsync(string message) => SendToUiAsync("toast", new { message });

    private Task SendToUiAsync(string type, object? payload)
    {
        if (IsDisposed || Disposing || _allowExit || _webView.IsDisposed || _webView.Disposing)
            return Task.CompletedTask;
        try
        {
            if (_webView.CoreWebView2 is null) return Task.CompletedTask;
            var json = JsonSerializer.Serialize(new { type, payload }, JsonOpts);
            if (InvokeRequired)
            {
                if (!IsHandleCreated) return Task.CompletedTask;
                BeginInvoke(() =>
                {
                    try
                    {
                        if (!IsDisposed && !Disposing && !_webView.IsDisposed && !_webView.Disposing)
                            _webView.CoreWebView2?.PostWebMessageAsJson(json);
                    }
                    catch { }
                });
            }
            else
            {
                _webView.CoreWebView2.PostWebMessageAsJson(json);
            }
        }
        catch { }
        return Task.CompletedTask;
    }

    private async Task SetUiPausedAsync(bool paused)
    {
        if (IsDisposed || Disposing || _allowExit || _webView.IsDisposed || _webView.Disposing) return;
        try
        {
            if (_webView.CoreWebView2 is null) return;
            await _webView.CoreWebView2.ExecuteScriptAsync($"window.__twinseatPaused = {(paused ? "true" : "false")};");
        }
        catch { }
    }

    private async void HideToTray()
    {
        try
        {
            if (IsDisposed || Disposing) return;
            Hide();
            await SetUiPausedAsync(true);
        }
        catch { }
    }

    private async void ShowFromTray()
    {
        try
        {
            if (IsDisposed || Disposing || _allowExit) return;
            Show();
            WindowState = FormWindowState.Normal;
            BringToFront();
            Activate();
            await SetUiPausedAsync(false);
            _ = PushStatusAsync();
        }
        catch { }
    }

    private async Task ExitAppAsync()
    {
        _allowExit = true;
        try { _cts.Cancel(); } catch { }
        try { _statusTimer.Stop(); } catch { }
        try { _updateTimer.Stop(); } catch { }
        try { _pipeServer.Dispose(); } catch { }
        try { _sessionManager.Dispose(); } catch { }
        try { _secureDesktopGuard.Restore(); } catch { }
        try { DisplayKeepAwake.Disable(); } catch { }
        try { await _sunshine.StopAsync(); } catch { }
        try { _showWindowEvent.Dispose(); } catch { }
        try { _trayIcon.Visible = false; _trayIcon.Dispose(); } catch { }
        try { _http.Dispose(); } catch { }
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
            if (stream is not null) using (var reader = new StreamReader(stream)) return reader.ReadToEnd();
        }
        return "<!DOCTYPE html><html><body style='background:#111;color:#b5ff7c;font-family:monospace;padding:24px'>TwinSeat UI resource missing.</body></html>";
    }
}
