using System.Diagnostics;
using System.Drawing;
using System.Reflection;
using System.Text.Json;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;
using Microsoft.Win32;
using TwinSeat.Core.Models;
using TwinSeat.Core.Services;
using TwinSeat.Core.Updates;
using TwinSeat.Streaming;
using TwinSeat.Win32;

namespace TwinSeat.Installer;

/// <summary>
/// Hardened Pixel Brutalist WebView2 Installer for TwinSeat/02.
/// </summary>
public sealed class InstallerForm : Form
{
    private const string CurrentInstallerVersion = "0.3.12";
    private readonly string _logPath;
    private readonly WebView2 _webView = new() { Dock = DockStyle.Fill };
    private readonly Label _loadingLabel = new()
    {
        Dock = DockStyle.Fill,
        Text = "TWINSEAT/02 INSTALLER — ЗАГРУЗКА...",
        ForeColor = Color.FromArgb(181, 255, 124),
        BackColor = Color.FromArgb(17, 19, 19),
        TextAlign = ContentAlignment.MiddleCenter,
        Font = new Font("Consolas", 12, FontStyle.Bold)
    };
    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromMinutes(10) };
    private readonly WindowsNetworkInspector _network = new();
    private readonly WindowsChildSessionManager _session = new();
    private string? _installedExePath;

    public InstallerForm(string logPath)
    {
        _logPath = logPath;
        Text = $"TwinSeat/02 — Installer v{CurrentInstallerVersion}";
        Width = 920;
        Height = 640;
        MinimumSize = new Size(760, 560);
        BackColor = Color.FromArgb(17, 19, 19);
        StartPosition = FormStartPosition.CenterScreen;
        Icon = LoadAppIcon();

        Controls.Add(_webView);
        _webView.DefaultBackgroundColor = Color.FromArgb(17, 19, 19);
        _webView.Visible = true;

        Load += async (_, _) => await InitAsync();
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

    private void Log(string msg)
    {
        try { File.AppendAllText(_logPath, $"[{DateTime.Now:HH:mm:ss}] {msg}{Environment.NewLine}"); } catch { }
    }

    private async Task InitAsync()
    {
        Log($"Installer v{CurrentInstallerVersion} started (elevated={WindowsSystemTools.IsElevated()})");

        var folders = new[]
        {
            Path.Combine(Path.GetTempPath(), $"TwinSeat-Installer-WV2-{Environment.UserName}"),
            Path.Combine(TwinSeatPaths.RootDir, "installer-wv2")
        };

        Exception? lastEx = null;
        foreach (var folder in folders)
        {
            try
            {
                Directory.CreateDirectory(folder);
                var env = await CoreWebView2Environment.CreateAsync(userDataFolder: folder);
                await _webView.EnsureCoreWebView2Async(env);
                _webView.CoreWebView2.Settings.AreDefaultContextMenusEnabled = false;
                _webView.CoreWebView2.Settings.IsStatusBarEnabled = false;
                _webView.CoreWebView2.WebMessageReceived += OnMessage;
                _webView.CoreWebView2.NavigationCompleted += (_, ev) =>
                {
                    Log($"Installer WebView2 NavigationCompleted ok={ev.IsSuccess} err={ev.WebErrorStatus}");
                };
                var uiFile = Path.Combine(folder, "installer.html");
                await File.WriteAllTextAsync(uiFile, LoadHtml());
                _webView.CoreWebView2.Navigate(new Uri(uiFile).AbsoluteUri);
                return;
            }
            catch (Exception ex)
            {
                lastEx = ex;
                Log($"WebView2 attempt failed ({folder}): {ex.Message}");
            }
        }

        _loadingLabel.ForeColor = Color.FromArgb(255, 209, 102);
        _loadingLabel.Text =
            "Для установщика нужен Microsoft Edge WebView2 Runtime.\n" +
            "https://developer.microsoft.com/microsoft-edge/webview2/\n\n" +
            $"Ошибка: {lastEx?.Message}";
        if (!Controls.Contains(_loadingLabel)) Controls.Add(_loadingLabel);
        _loadingLabel.BringToFront();
    }

    private async void OnMessage(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        try
        {
            using var doc = JsonDocument.Parse(e.WebMessageAsJson);
            var root = doc.RootElement;
            var action = root.TryGetProperty("action", out var a) ? a.GetString() : "";

            switch (action)
            {
                case "ready":
                    var defaultDir = Path.Combine(
                        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                        "Programs", "TwinSeat");
                    await SendAsync("init", new
                    {
                        installDir = defaultDir,
                        os = WindowsChildSessionManager.GetWindowsEditionSummary(),
                        win11Pro = _session.IsChildSessionsSupported(),
                        elevated = WindowsSystemTools.IsElevated(),
                        tailscaleIp = _network.DetectTailscaleIpv4(),
                        version = CurrentInstallerVersion
                    });
                    break;

                case "browse":
                    using (var dlg = new FolderBrowserDialog { Description = "Выбери папку установки TwinSeat" })
                    {
                        if (dlg.ShowDialog(this) == DialogResult.OK)
                            await SendAsync("installDir", new { path = Path.Combine(dlg.SelectedPath, "TwinSeat") });
                    }
                    break;

                case "elevate":
                    var self = Environment.ProcessPath ?? Application.ExecutablePath;
                    if (WindowsSystemTools.RestartAsAdministrator(self, ""))
                        Application.Exit();
                    break;

                case "install":
                    await RunInstallAsync(
                        root.GetProperty("installDir").GetString() ?? "",
                        root.GetProperty("desktopShortcut").GetBoolean(),
                        root.GetProperty("startMenuShortcut").GetBoolean(),
                        root.GetProperty("autostart").GetBoolean(),
                        root.GetProperty("downloadSunshine").GetBoolean(),
                        root.GetProperty("applyDwm").GetBoolean(),
                        root.GetProperty("configureFirewall").GetBoolean());
                    break;

                case "launchApp":
                    if (!string.IsNullOrWhiteSpace(_installedExePath) && File.Exists(_installedExePath))
                    {
                        Log($"Launching installed app: {_installedExePath}");
                        var proc = Process.Start(new ProcessStartInfo
                        {
                            FileName = _installedExePath,
                            Arguments = "--host",
                            WorkingDirectory = Path.GetDirectoryName(_installedExePath) ?? "",
                            UseShellExecute = true
                        });
                        if (proc is null)
                            await SendAsync("error", new { message = "Не удалось запустить TwinSeat.exe." });
                        else
                            Application.Exit();
                    }
                    else
                    {
                        await SendAsync("error", new { message = $"Файл не найден: {_installedExePath}" });
                    }
                    break;

                case "close":
                    Application.Exit();
                    break;
            }
        }
        catch (Exception ex)
        {
            Log($"Message error: {ex}");
            await SendAsync("error", new { message = ex.Message });
        }
    }

    private async Task RunInstallAsync(
        string installDir,
        bool desktopShortcut,
        bool startMenuShortcut,
        bool autostart,
        bool downloadSunshine,
        bool applyDwm,
        bool configureFirewall)
    {
        try
        {
            await ProgressAsync(5, "Подготовка директорий TwinSeat...");
            Directory.CreateDirectory(installDir);
            TwinSeatPaths.EnsureBaseDirectories();

            // Stop any running TwinSeat instance before overwriting the executable
            foreach (var proc in Process.GetProcessesByName("TwinSeat"))
            {
                try
                {
                    await ProgressAsync(8, $"Остановка запущенного TwinSeat (PID {proc.Id})...");
                    proc.Kill(entireProcessTree: true);
                    proc.WaitForExit(3000);
                }
                catch { }
            }

            var targetExe = Path.Combine(installDir, "TwinSeat.exe");
            var versionedSibling = Path.Combine(AppContext.BaseDirectory, $"TwinSeat-v{CurrentInstallerVersion}.exe");

            // Only use a bundled offline sibling if it matches THIS installer version exactly —
            // never accidentally copy an older TwinSeat.exe sitting in Downloads!
            if (File.Exists(versionedSibling) && !string.Equals(versionedSibling, targetExe, StringComparison.OrdinalIgnoreCase))
            {
                await ProgressAsync(25, $"Копирование локального TwinSeat-v{CurrentInstallerVersion}.exe...");
                File.Copy(versionedSibling, targetExe, overwrite: true);
            }
            else
            {
                await ProgressAsync(15, "Загрузка последнего релиза с Nuttme11/TwinSeat...");
                var updater = new GitHubReleaseUpdater(_http);
                var check = await updater.CheckForUpdateAsync("Nuttme11/TwinSeat", "0.0.0");
                if (!check.IsSuccess || check.Value is null || string.IsNullOrWhiteSpace(check.Value.DownloadUrl))
                {
                    await SendAsync("error", new { message = $"Не удалось найти релиз TwinSeat: {check.ErrorMessage}" });
                    return;
                }

                await ProgressAsync(28, $"Скачивание v{check.Value.LatestVersion} и проверка SHA-256...");
                var dl = await updater.DownloadAndVerifyAsync(check.Value, TwinSeatPaths.UpdatesDir);
                if (!dl.IsSuccess)
                {
                    await SendAsync("error", new { message = dl.ErrorMessage });
                    return;
                }

                File.Copy(dl.Value!, targetExe, overwrite: true);
                try { File.Delete(dl.Value!); } catch { }
            }

            _installedExePath = targetExe;
            Log($"Installed TwinSeat.exe to {targetExe}");
            await ProgressAsync(48, "TwinSeat.exe установлен и проверен.");

            if (downloadSunshine)
            {
                var dlSun = new SunshineDownloader(_http);
                var p = new Progress<(int Percent, string Status)>(x => _ = ProgressAsync(50 + (int)(x.Percent * 0.30), x.Status));
                var sunRes = await dlSun.DownloadAndExtractPortableAsync(TwinSeatPaths.SunshineDir, p);
                if (!sunRes.IsSuccess)
                    await ProgressAsync(78, $"[WARN] Sunshine: {sunRes.ErrorMessage}");
            }

            var store = new ConfigStore(TwinSeatPaths.ConfigPath);
            var cfg = await store.LoadAsync();
            var allocator = new PortAllocator(_network);
            var allocRes = allocator.Allocate(cfg.BasePort);
            var ports = allocRes.IsSuccess ? allocRes.Value! : new StreamingPortBlock(cfg.BasePort);
            await ProgressAsync(82, $"Создание конфигурации (порты {ports.HttpsPort}–{ports.RtspPort})...");
            cfg = cfg with { BasePort = ports.HttpPort, AutostartEnabled = autostart, ApplyDwm60FpsTweak = applyDwm, AutoConfigureFirewall = configureFirewall };
            await store.SaveAsync(cfg);

            await new SunshineHostManager().EnsureConfigAsync(cfg, ports, _network.DetectTailscaleIpv4());

            if (applyDwm && WindowsSystemTools.IsElevated())
            {
                await ProgressAsync(86, "Применение DWMFRAMEINTERVAL (60 FPS + бэкап)...");
                new RegistryTweakService(TwinSeatPaths.DwmBackupPath).ApplyDwmFrameIntervalForFps(60);
            }

            if (configureFirewall && WindowsSystemTools.IsElevated())
            {
                await ProgressAsync(89, "Настройка Windows Firewall (LAN + Tailscale)...");
                WindowsSystemTools.ConfigureFirewallRules(new StreamingPortBlock(cfg.BasePort));
            }

            if (desktopShortcut)
            {
                await ProgressAsync(92, "Создание ярлыка на рабочем столе...");
                CreateShortcut(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), "TwinSeat.lnk"), targetExe);
            }
            if (startMenuShortcut)
            {
                await ProgressAsync(94, "Добавление в меню Пуск...");
                var smDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.StartMenu), "Programs", "TwinSeat");
                Directory.CreateDirectory(smDir);
                CreateShortcut(Path.Combine(smDir, "TwinSeat.lnk"), targetExe);
            }

            if (autostart)
            {
                await ProgressAsync(96, "Регистрация автозапуска...");
                WindowsSystemTools.SetElevatedAutostart(true, targetExe);
            }

            RegisterUninstallEntry(installDir, targetExe);
            await ProgressAsync(100, "УСТАНОВКА ЗАВЕРШЕНА // READY");
            await SendAsync("done", new { exePath = targetExe });
        }
        catch (Exception ex)
        {
            Log($"Install failed: {ex}");
            await SendAsync("error", new { message = ex.Message });
        }
    }

    private static void CreateShortcut(string lnkPath, string targetExe)
    {
        var ps = $"""
            $ws = New-Object -ComObject WScript.Shell
            $s = $ws.CreateShortcut('{lnkPath.Replace("'", "''")}')
            $s.TargetPath = '{targetExe.Replace("'", "''")}'
            $s.Arguments = '--host'
            $s.WorkingDirectory = '{Path.GetDirectoryName(targetExe)?.Replace("'", "''") ?? ""}'
            $s.Description = 'TwinSeat/02 — Dual-Seat Remote Gaming & Work Deck'
            $s.Save()
            """;
        using var p = Process.Start(new ProcessStartInfo
        {
            FileName = "powershell.exe",
            Arguments = $"-NoProfile -NonInteractive -Command \"{ps.Replace("\r", " ").Replace("\n", "; ")}\"",
            UseShellExecute = false,
            CreateNoWindow = true
        });
        p?.WaitForExit(5000);
    }

    private static void RegisterUninstallEntry(string installDir, string targetExe)
    {
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(@"Software\Microsoft\Windows\CurrentVersion\Uninstall\TwinSeat");
            key.SetValue("DisplayName", "TwinSeat/02");
            key.SetValue("DisplayVersion", CurrentInstallerVersion);
            key.SetValue("Publisher", "Nuttme11");
            key.SetValue("InstallLocation", installDir);
            key.SetValue("DisplayIcon", targetExe);
            key.SetValue("UninstallString", $"powershell.exe -NoProfile -Command \"Remove-Item -Recurse -Force '{installDir.Replace("'", "''")}'; Remove-Item -Force 'HKCU:\\Software\\Microsoft\\Windows\\CurrentVersion\\Uninstall\\TwinSeat'\"");
        }
        catch { }
    }

    private Task ProgressAsync(int percent, string message) { Log(message); return SendAsync("progress", new { percent, message }); }

    private Task SendAsync(string type, object payload)
    {
        if (IsDisposed || _webView.CoreWebView2 is null) return Task.CompletedTask;
        var json = JsonSerializer.Serialize(new { type, payload });
        if (InvokeRequired) BeginInvoke(() => _webView.CoreWebView2?.PostWebMessageAsJson(json));
        else _webView.CoreWebView2.PostWebMessageAsJson(json);
        return Task.CompletedTask;
    }

    private static string LoadHtml()
    {
        var asm = Assembly.GetExecutingAssembly();
        var name = asm.GetManifestResourceNames().FirstOrDefault(n => n.EndsWith("wwwroot.installer.html", StringComparison.OrdinalIgnoreCase));
        if (name is not null)
        {
            using var s = asm.GetManifestResourceStream(name);
            if (s is not null) using (var r = new StreamReader(s)) return r.ReadToEnd();
        }
        return "<html><body style='background:#111;color:#b5ff7c;font-family:monospace'>Installer UI missing</body></html>";
    }
}
