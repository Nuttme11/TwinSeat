using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using Microsoft.Win32;
using TwinSeat.Core.Abstractions;
using TwinSeat.Core.Common;

namespace TwinSeat.Win32;

/// <summary>
/// Manages native Windows 11 Pro Child Sessions via documented <c>wtsapi32.dll</c> + typed COM
/// <see cref="IMsRdpExtendedSettings"/> (<c>ConnectToChildSession = true</c>).
/// Also manages a safe session-guarded Startup launcher so <c>TwinSeat.exe --seat</c> starts
/// automatically inside the Child Session logon WITHOUT requiring <c>SE_TCB_NAME</c> (LocalSystem).
/// </summary>
public sealed partial class WindowsChildSessionManager : ISessionManager, IDisposable
{
    private const uint WtsCurrentSession = unchecked((uint)-1);
    private const uint TokenAllAccess = 0xF01FF;
    private const uint CreateUnicodeEnvironment = 0x00000400;
    private const uint CreateNoWindow = 0x08000000;

    private Thread? _rdpUiThread;
    private Form? _rdpHostForm;
    private dynamic? _rdpControl;

    [ComImport]
    [Guid("302D8188-0052-4807-806A-362B628F9AC5")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMsRdpExtendedSettings
    {
        void put_Property(
            [MarshalAs(UnmanagedType.BStr)] string bstrPropertyName,
            [In, MarshalAs(UnmanagedType.Struct)] ref object pValue);

        [return: MarshalAs(UnmanagedType.Struct)]
        object get_Property(
            [MarshalAs(UnmanagedType.BStr)] string bstrPropertyName);
    }

    [LibraryImport("wtsapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool WTSEnableChildSessions([MarshalAs(UnmanagedType.Bool)] bool bEnable);

    [LibraryImport("wtsapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool WTSIsChildSessionsEnabled([MarshalAs(UnmanagedType.Bool)] out bool pbEnabled);

    [LibraryImport("wtsapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool WTSGetChildSessionId(out uint pSessionId);

    [LibraryImport("wtsapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool WTSLogoffSession(IntPtr hServer, uint sessionId, [MarshalAs(UnmanagedType.Bool)] bool bWait);

    [LibraryImport("wtsapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool WTSQueryUserToken(uint sessionId, out IntPtr phToken);

    [LibraryImport("kernel32.dll")]
    private static partial uint WTSGetActiveConsoleSessionId();

    [LibraryImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DuplicateTokenEx(
        IntPtr hExistingToken,
        uint dwDesiredAccess,
        IntPtr lpTokenAttributes,
        int impersonationLevel,
        int tokenType,
        out IntPtr phNewToken);

    [LibraryImport("userenv.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CreateEnvironmentBlock(out IntPtr lpEnvironment, IntPtr hToken, [MarshalAs(UnmanagedType.Bool)] bool bInherit);

    [LibraryImport("userenv.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DestroyEnvironmentBlock(IntPtr lpEnvironment);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CloseHandle(IntPtr hObject);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CreateProcessAsUserW(
        IntPtr hToken,
        string? lpApplicationName,
        string lpCommandLine,
        IntPtr lpProcessAttributes,
        IntPtr lpThreadAttributes,
        bool bInheritHandles,
        uint dwCreationFlags,
        IntPtr lpEnvironment,
        string? lpCurrentDirectory,
        ref STARTUPINFOW lpStartupInfo,
        out PROCESS_INFORMATION lpProcessInformation);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct STARTUPINFOW
    {
        public int cb;
        public string? lpReserved;
        public string? lpDesktop;
        public string? lpTitle;
        public int dwX, dwY, dwXSize, dwYSize, dwXCountChars, dwYCountChars, dwFillAttribute, dwFlags;
        public short wShowWindow, cbReserved2;
        public IntPtr lpReserved2, hStdInput, hStdOutput, hStdError;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PROCESS_INFORMATION
    {
        public IntPtr hProcess;
        public IntPtr hThread;
        public int dwProcessId;
        public int dwThreadId;
    }

    public static bool IsCurrentProcessInChildSession()
    {
        try
        {
            var mySession = (uint)Process.GetCurrentProcess().SessionId;
            var consoleSession = WTSGetActiveConsoleSessionId();
            if (consoleSession == WtsCurrentSession) return false;
            return mySession != consoleSession;
        }
        catch
        {
            return false;
        }
    }

    public static string AutoSeatStartupScriptPath =>
        Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.Startup),
            "TwinSeat-AutoSeat.cmd");

    /// <summary>
    /// Installs a lightweight session-guarded Startup launcher so the moment Windows logs into Seat 2,
    /// <c>TwinSeat.exe --auto-seat-if-child</c> launches Sunshine inside Seat 2 automatically.
    /// Does NOTHING on the main physical console session.
    /// </summary>
    public static void EnsureAutoSeatStartupLauncher(string exePath)
    {
        try
        {
            var content = $"@echo off\r\nstart \"\" \"{exePath}\" --auto-seat-if-child\r\n";
            Directory.CreateDirectory(Path.GetDirectoryName(AutoSeatStartupScriptPath)!);
            File.WriteAllText(AutoSeatStartupScriptPath, content);
        }
        catch { }
    }

    public static void RemoveAutoSeatStartupLauncher()
    {
        try { if (File.Exists(AutoSeatStartupScriptPath)) File.Delete(AutoSeatStartupScriptPath); } catch { }
    }

    public bool IsChildSessionsSupported()
    {
        try
        {
            if (Environment.OSVersion.Version.Build < 22000)
                return false;

            using var key = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion");
            var edition = key?.GetValue("EditionID")?.ToString() ?? string.Empty;
            return !edition.Contains("Core", StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    public bool IsChildSessionsEnabled()
    {
        try { return WTSIsChildSessionsEnabled(out var enabled) && enabled; }
        catch { return false; }
    }

    public Result EnsureChildSessionsEnabled()
    {
        if (!IsChildSessionsSupported())
            return Result.Failure("Для Child Sessions нужна Windows 11 Pro / Enterprise (Build 22000+).", "OS_UNSUPPORTED");

        try
        {
            if (IsChildSessionsEnabled())
                return Result.Success();

            var ok = WTSEnableChildSessions(true);
            return ok
                ? Result.Success()
                : Result.Failure($"WTSEnableChildSessions вернул ошибку Win32 {Marshal.GetLastWin32Error()}. Запусти TwinSeat от имени администратора.", "WTS_ENABLE_FAILED");
        }
        catch (Exception ex)
        {
            return Result.Failure($"Ошибка проверки Child Session: {ex.Message}", "WTS_ERROR");
        }
    }

    public int? FindActiveChildSessionId()
    {
        try
        {
            if (WTSGetChildSessionId(out var sessionId) && sessionId != 0 && sessionId != WtsCurrentSession)
                return (int)sessionId;
        }
        catch { }
        return null;
    }

    public Task<Result> StartOrAttachSeat2Async(CancellationToken ct = default) =>
        StartOrAttachSeat2Async(log: null, ct);

    public async Task<Result> StartOrAttachSeat2Async(Action<string>? log, CancellationToken ct = default)
    {
        var enabled = EnsureChildSessionsEnabled();
        if (!enabled.IsSuccess)
            return enabled;

        var existingId = FindActiveChildSessionId();
        if (existingId.HasValue)
        {
            log?.Invoke($"Child Session уже активна (#{existingId.Value}).");
            return Result.Success();
        }

        var tcs = new TaskCompletionSource<Result>(TaskCreationOptions.RunContinuationsAsynchronously);

        _rdpUiThread = new Thread(() =>
        {
            // Application.ThreadException is per-thread in WinForms — catch background RDP STA errors
            // so Windows NEVER pops up the default "Необработанное исключение" dialog on reboot/disconnect!
            Application.ThreadException += (_, exArgs) =>
            {
                log?.Invoke($"RDP STA thread warning (suppressed): {exArgs.Exception.Message}");
            };

            try
            {
                log?.Invoke("Создание скрытого click-through окна MsTscAx (ConnectToChildSession)...");
                var form = new NonBlockingRdpHostForm
                {
                    Text = "TwinSeat-ChildHost",
                    FormBorderStyle = FormBorderStyle.None,
                    ShowInTaskbar = false,
                    Opacity = 0.01,
                    Width = 320,
                    Height = 180,
                    StartPosition = FormStartPosition.Manual,
                    Left = 0,
                    Top = 0
                };

                var clsid = Type.GetTypeFromProgID("MsTscAx.MsTscAx.11")
                         ?? Type.GetTypeFromProgID("MsTscAx.MsTscAx.10")
                         ?? Type.GetTypeFromProgID("MsTscAx.MsTscAx.9")
                         ?? Type.GetTypeFromCLSID(new Guid("A3BC03A0-041D-42E3-AD22-882B7865C9C5"));

                if (clsid is null)
                {
                    tcs.TrySetResult(Result.Failure("ActiveX-компонент MsTscAx не найден в Windows.", "MSTSCAX_MISSING"));
                    return;
                }

                var host = new AxRdpHost(clsid.GUID.ToString("B")) { Dock = DockStyle.Fill };
                form.Controls.Add(host);
                _rdpHostForm = form;

                form.Load += (_, _) =>
                {
                    try
                    {
                        var ocxObj = host.GetActiveX();
                        dynamic ocx = ocxObj;
                        _rdpControl = ocx;

                        ocx.Server = "localhost";
                        ocx.DesktopWidth = 1920;
                        ocx.DesktopHeight = 1080;
                        ocx.ColorDepth = 32;

                        try
                        {
                            dynamic adv = ocx.AdvancedSettings9;
                            adv.EnableCredSspSupport = true;
                            adv.AuthenticationLevel = 0;
                            adv.NegotiateSecurityLayer = false;
                            adv.AudioRedirectionMode = 0; // Keep isolated Remote Audio endpoint inside Seat 2; ProcessAudioMuter silences Seat 1 bleed
                            adv.AudioCaptureRedirectionMode = false; // Do NOT hijack Seat 1's microphone into Seat 2
                            adv.RedirectClipboard = true;
                            adv.RedirectPrinters = false;
                            adv.RedirectSmartCards = false;
                            adv.DisplayConnectionBar = false;
                            adv.SmartSizing = true;

                            // Never steal keyboard/mouse input or Win/Alt+Tab hooks from Seat 1!
                            try { adv.GrabFocusOnConnect = false; } catch { }
                            try { adv.KeyboardHookMode = 0; } catch { }
                            try { adv.EnableWindowsKey = 0; } catch { }
                        }
                        catch (Exception advEx)
                        {
                            log?.Invoke($"AdvancedSettings warning: {advEx.Message}");
                        }

                        // Crucial typed IUnknown COM call (vtable slot 3) — MUST be set BEFORE Connect()!
                        if (ocxObj is IMsRdpExtendedSettings extSettings)
                        {
                            object enableChild = true;
                            extSettings.put_Property("ConnectToChildSession", ref enableChild);
                            var verify = extSettings.get_Property("ConnectToChildSession");
                            log?.Invoke($"IMsRdpExtendedSettings.ConnectToChildSession = {verify}");
                        }
                        else
                        {
                            tcs.TrySetResult(Result.Failure("Интерфейс IMsRdpExtendedSettings не поддерживается этим MsTscAx.", "EXT_SETTINGS_MISSING"));
                            return;
                        }

                        ocx.Connect();
                        log?.Invoke("Вызван MsTscAx.Connect()...");
                        tcs.TrySetResult(Result.Success());
                    }
                    catch (Exception ex)
                    {
                        tcs.TrySetResult(Result.Failure($"Ошибка подключения Child Session: {ex.Message}", "RDP_CONNECT_FAILED"));
                    }
                };

                Application.Run(form);
            }
            catch (Exception ex)
            {
                tcs.TrySetResult(Result.Failure($"Сбой инициализации Child Session: {ex.Message}", "CHILD_INIT_FAILED"));
            }
        });

        _rdpUiThread.SetApartmentState(ApartmentState.STA);
        _rdpUiThread.IsBackground = true;
        _rdpUiThread.Start();

        var initResult = await tcs.Task.WaitAsync(TimeSpan.FromSeconds(15), ct).ConfigureAwait(false);
        if (!initResult.IsSuccess)
            return initResult;

        // Wait up to 15s for Windows to actually assign the Child Session ID
        for (var i = 0; i < 30; i++)
        {
            await Task.Delay(500, ct).ConfigureAwait(false);
            var cid = FindActiveChildSessionId();
            if (cid.HasValue)
            {
                log?.Invoke($"Windows создал Child Session #{cid.Value}.");
                return Result.Success();
            }
        }

        return Result.Failure(
            "MsTscAx.Connect() вызван, но Windows не выдал ID Child Session за 15 сек. Проверь, включены ли Удалённые рабочие столы / Child Sessions (Win 11 Pro).",
            "CHILD_SESSION_TIMEOUT");
    }

    public Result TryLaunchProcessInSession(int sessionId, string exePath, string arguments)
    {
        IntPtr userToken = IntPtr.Zero;
        IntPtr primaryToken = IntPtr.Zero;
        IntPtr envBlock = IntPtr.Zero;

        try
        {
            if (!WTSQueryUserToken((uint)sessionId, out userToken))
            {
                var err = Marshal.GetLastWin32Error();
                return Result.Failure($"WTSQueryUserToken error {err} (expected without SYSTEM; Startup-агент запустит автоматически).", "WTS_TOKEN_PRIVILEGE");
            }

            if (!DuplicateTokenEx(userToken, TokenAllAccess, IntPtr.Zero, 2, 1, out primaryToken))
                return Result.Failure($"DuplicateTokenEx error {Marshal.GetLastWin32Error()}.", "TOKEN_DUP_FAILED");

            CreateEnvironmentBlock(out envBlock, primaryToken, false);
            var si = new STARTUPINFOW { cb = Marshal.SizeOf<STARTUPINFOW>(), lpDesktop = @"winsta0\default" };
            if (!CreateProcessAsUserW(primaryToken, null, $"\"{exePath}\" {arguments}", IntPtr.Zero, IntPtr.Zero, false, CreateUnicodeEnvironment | CreateNoWindow, envBlock, Path.GetDirectoryName(exePath), ref si, out var pi))
                return Result.Failure($"CreateProcessAsUserW error {Marshal.GetLastWin32Error()}.", "CREATE_PROC_FAILED");

            CloseHandle(pi.hThread);
            CloseHandle(pi.hProcess);
            return Result.Success();
        }
        catch (Exception ex)
        {
            return Result.Failure(ex.Message, "SESSION_LAUNCH_ERROR");
        }
        finally
        {
            if (envBlock != IntPtr.Zero) DestroyEnvironmentBlock(envBlock);
            if (primaryToken != IntPtr.Zero) CloseHandle(primaryToken);
            if (userToken != IntPtr.Zero) CloseHandle(userToken);
        }
    }

    public Task<Result> StopSeat2Async(CancellationToken ct = default)
    {
        try
        {
            if (_rdpControl is not null)
            {
                try { _rdpControl.Disconnect(); } catch { }
                _rdpControl = null;
            }
            var hostForm = _rdpHostForm;
            _rdpHostForm = null;
            if (hostForm is { IsDisposed: false, Disposing: false, IsHandleCreated: true })
            {
                try
                {
                    hostForm.BeginInvoke(() =>
                    {
                        try { if (!hostForm.IsDisposed) hostForm.Close(); } catch { }
                    });
                }
                catch { }
            }
            var id = FindActiveChildSessionId();
            if (id.HasValue) WTSLogoffSession(IntPtr.Zero, (uint)id.Value, false);
        }
        catch { }
        return Task.FromResult(Result.Success());
    }

    public static string GetWindowsEditionSummary()
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion");
            var product = key?.GetValue("ProductName")?.ToString() ?? "Windows";
            var build = Environment.OSVersion.Version.Build;
            if (build >= 22000 && product.Contains("Windows 10", StringComparison.OrdinalIgnoreCase))
                product = product.Replace("Windows 10", "Windows 11", StringComparison.OrdinalIgnoreCase);
            return $"{product} (Build {build})";
        }
        catch { return Environment.OSVersion.VersionString; }
    }

    public void Dispose() => _ = StopSeat2Async();

    private sealed class AxRdpHost(string clsid) : AxHost(clsid)
    {
        public object GetActiveX() => GetOcx() ?? throw new InvalidOperationException("MsTscAx OCX instance is null.");
    }

    /// <summary>
    /// Keeps the loopback Child Session ActiveX control alive for DWM/Sunshine rendering
    /// while remaining 100% click-through and focus-proof so Seat 1's mouse and keyboard
    /// are never blocked or hijacked.
    /// </summary>
    private sealed class NonBlockingRdpHostForm : Form
    {
        private const int WsExToolWindow = 0x00000080;
        private const int WsExNoActivate = 0x08000000;
        private const int WsExTransparent = 0x00000020;
        private const int WsExLayered = 0x00080000;
        private const int WmMouseActivate = 0x0021;
        private const int WmNcHitTest = 0x0084;
        private const int MaNoActivate = 3;
        private const int HtTransparent = -1;

        protected override bool ShowWithoutActivation => true;

        protected override CreateParams CreateParams
        {
            get
            {
                var cp = base.CreateParams;
                cp.ExStyle |= WsExToolWindow | WsExNoActivate | WsExTransparent | WsExLayered;
                return cp;
            }
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == WmMouseActivate)
            {
                m.Result = (IntPtr)MaNoActivate;
                return;
            }
            if (m.Msg == WmNcHitTest)
            {
                m.Result = (IntPtr)HtTransparent;
                return;
            }
            base.WndProc(ref m);
        }
    }
}
