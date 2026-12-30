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
/// Pixel Brutalist WebView2 Installer for TwinSeat/02.
/// Installs TwinSeat.exe (offline sibling file or latest verified GitHub Release),
/// optionally downloads portable Sunshine, configures shortcuts, autostart, Firewall, and DWM tweak.
/// </summary>
public sealed class InstallerForm : Form
{
    private readonly WebView2 _webView = new() { Dock = DockStyle.Fill };
    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromMinutes(10) };
    private readonly WindowsNetworkInspector _network = new();
    private readonly WindowsChildSessionManager _session = new();
    private string? _installedExePath;

    public InstallerForm()
    {
        Text = "TwinSeat/02 — Installer";
        Width = 920;
        Height = 640;
        MinimumSize = new Size(760, 560);
        FormBorderStyle = FormBorderStyle.Sizable;
        BackColor = Color.FromArgb(17, 19, 19);
        StartPosition = FormStartPosition.CenterScreen;

        Controls.Add(_webView);
        Load += async (_, _) => await InitAsync();
    }

    private async Task InitAsync()
    {
        var userData = Path.Combine(Path.GetTempPath(), "TwinSeat-Installer-WebView2");
        var env = await CoreWebView2Environment.CreateAsync(userDataFolder: userData);
        await _webView.EnsureCoreWebView2Async(env);
        _webView.CoreWebView2.Settings.AreDefaultContextMenusEnabled = false;
        _webView.CoreWebView2.Settings.IsStatusBarEnabled = false;
        _webView.CoreWebView2.WebMessageReceived += OnMessage;
        _webView.CoreWebView2.NavigateToString(LoadHtml());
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
                        version = "0.2.0"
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
                    var dir = root.GetProperty("installDir").GetString() ?? "";
                    var desktopSc = root.GetProperty("desktopShortcut").GetBoolean();
                    var startSc = root.GetProperty("startMenuShortcut").GetBoolean();
                    var autostart = root.GetProperty("autostart").GetBoolean();
                    var dlSunshine = root.GetProperty("downloadSunshine").GetBoolean();
                    var applyDwm = root.GetProperty("applyDwm").GetBoolean();
                    var configFw = root.GetProperty("configureFirewall").GetBoolean();
                    await RunInstallAsync(dir, desktopSc, startSc, autostart, dlSunshine, applyDwm, configFw);
                    break;

                case "launchApp":
                    if (!string.IsNullOrWhiteSpace(_installedExePath) && File.Exists(_installedExePath))
                    {
                        Process.Start(new ProcessStartInfo { FileName = _installedExePath, UseShellExecute = true });
                        Application.Exit();
                    }
                    break;

                case "close":
                    Application.Exit();
                    break;
            }
        }
        catch (Exception ex)
        {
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

            var targetExe = Path.Combine(installDir, "TwinSeat.exe");
            var localSibling = Path.Combine(AppContext.BaseDirectory, "TwinSeat.exe");

            // 1. Copy sibling TwinSeat.exe if bundled offline, otherwise download verified GitHub Release
            if (File.Exists(localSibling) && !string.Equals(localSibling, targetExe, StringComparison.OrdinalIgnoreCase))
            {
                await ProgressAsync(25, "Копирование локального TwinSeat.exe...");
                File.Copy(localSibling, targetExe, overwrite: true);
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

                File.Move(dl.Value!, targetExe, overwrite: true);
            }

            _installedExePath = targetExe;
            await ProgressAsync(48, "TwinSeat.exe установлен и проверен.");

            // 2. Optional portable Sunshine download
            if (downloadSunshine)
            {
                var dlSun = new SunshineDownloader(_http);
                var p = new Progress<(int Percent, string Status)>(x =>
                {
                    var mapped = 50 + (int)(x.Percent * 0.30);
                    _ = ProgressAsync(mapped, x.Status);
                });
                var sunRes = await dlSun.DownloadAndExtractPortableAsync(TwinSeatPaths.SunshineDir, p);
                if (!sunRes.IsSuccess)
                    await ProgressAsync(78, $"[WARN] Sunshine: {sunRes.ErrorMessage}");
            }

            // 3. Generate initial config.json with safe conflict-free Sunshine config
            await ProgressAsync(82, "Создание конфигурации (порты 48984–49010)...");
            var store = new ConfigStore(TwinSeatPaths.ConfigPath);
            var cfg = await store.LoadAsync();
            cfg = cfg with { AutostartEnabled = autostart, ApplyDwm60FpsTweak = applyDwm, AutoConfigureFirewall = configureFirewall };
            await store.SaveAsync(cfg);

            var sunMgr = new SunshineHostManager();
            await sunMgr.EnsureConfigAsync(cfg, new StreamingPortBlock(cfg.BasePort), _network.DetectTailscaleIpv4());

            // 4. Optional DWM 60 FPS tweak & Firewall rules
            if (applyDwm && WindowsSystemTools.IsElevated())
            {
                await ProgressAsync(86, "Применение DWMFRAMEINTERVAL (60 FPS + бэкап)...");
                new RegistryTweakService(TwinSeatPaths.DwmBackupPath).ApplyDwmFrameIntervalForFps(60);
            }

            if (configureFirewall && WindowsSystemTools.IsElevated())
            {
                await ProgressAsync(89, "Настройка Windows Firewall (только LAN + Tailscale)...");
                WindowsSystemTools.ConfigureFirewallRules(new StreamingPortBlock(cfg.BasePort));
            }

            // 5. Shortcuts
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

            // 6. Autostart & Uninstall registration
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
            await SendAsync("error", new { message = ex.Message });
        }
    }

    private static void CreateShortcut(string lnkPath, string targetExe)
    {
        var ps = $"""
            $ws = New-Object -ComObject WScript.Shell
            $s = $ws.CreateShortcut('{lnkPath.Replace("'", "''")}')
            $s.TargetPath = '{targetExe.Replace("'", "''")}'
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
            key.SetValue("DisplayVersion", "0.2.0");
            key.SetValue("Publisher", "Nuttme11");
            key.SetValue("InstallLocation", installDir);
            key.SetValue("DisplayIcon", targetExe);
            key.SetValue("UninstallString", $"powershell.exe -NoProfile -Command \"Remove-Item -Recurse -Force '{installDir.Replace("'", "''")}'; Remove-Item -Force 'HKCU:\\Software\\Microsoft\\Windows\\CurrentVersion\\Uninstall\\TwinSeat'\"");
        }
        catch { }
    }

    private Task ProgressAsync(int percent, string message) =>
        SendAsync("progress", new { percent, message });

    private Task SendAsync(string type, object payload)
    {
        if (IsDisposed || _webView.CoreWebView2 is null) return Task.CompletedTask;
        var json = JsonSerializer.Serialize(new { type, payload });
        if (InvokeRequired)
            BeginInvoke(() => _webView.CoreWebView2?.PostWebMessageAsJson(json));
        else
            _webView.CoreWebView2.PostWebMessageAsJson(json);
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
