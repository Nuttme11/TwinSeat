using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using Microsoft.Win32;
using TwinSeat.Core.Abstractions;
using TwinSeat.Core.Common;

namespace TwinSeat.Win32;

/// <summary>
/// Manages native Windows 11 Pro Child Sessions via documented <c>wtsapi32.dll</c> + ActiveX <c>MsTscAx</c>
/// (<c>ConnectToChildSession = true</c>) and spawns <c>TwinSeat.exe --seat</c> inside Seat 2 using
/// <c>WTSQueryUserToken</c> + <c>CreateProcessAsUserW</c>. Zero <c>termsrv.dll</c> patching, zero VM.
/// </summary>
public sealed partial class WindowsChildSessionManager : ISessionManager, IDisposable
{
    private const uint WtsCurrentSession = unchecked((uint)-1);
    private const uint TokenDuplicate = 0x0002;
    private const uint TokenAssignPrimary = 0x0001;
    private const uint TokenQuery = 0x0008;
    private const uint TokenAllAccess = 0xF01FF;
    private const uint CreateUnicodeEnvironment = 0x00000400;
    private const uint CreateNoWindow = 0x08000000;

    private Thread? _rdpUiThread;
    private Form? _rdpHostForm;
    private dynamic? _rdpControl;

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
        try
        {
            return WTSIsChildSessionsEnabled(out var enabled) && enabled;
        }
        catch
        {
            return false;
        }
    }

    public Result EnsureChildSessionsEnabled()
    {
        if (!IsChildSessionsSupported())
            return Result.Failure("Child Sessions require Windows 11 Pro / Enterprise / Education.", "OS_UNSUPPORTED");

        try
        {
            if (IsChildSessionsEnabled())
                return Result.Success();

            var ok = WTSEnableChildSessions(true);
            return ok
                ? Result.Success()
                : Result.Failure($"WTSEnableChildSessions failed (Win32 error {Marshal.GetLastWin32Error()}). Restart TwinSeat as Administrator.", "WTS_ENABLE_FAILED");
        }
        catch (Exception ex)
        {
            return Result.Failure($"Child Session check failed: {ex.Message}", "WTS_ERROR");
        }
    }

    public int? FindActiveChildSessionId()
    {
        try
        {
            if (WTSGetChildSessionId(out var sessionId) && sessionId != 0 && sessionId != WtsCurrentSession)
                return (int)sessionId;
        }
        catch
        {
            // Ignore when unsupported
        }

        return null;
    }

    public async Task<Result> StartOrAttachSeat2Async(CancellationToken ct = default)
    {
        var enabled = EnsureChildSessionsEnabled();
        if (!enabled.IsSuccess)
            return enabled;

        var existingId = FindActiveChildSessionId();
        if (existingId.HasValue)
            return Result.Success();

        var tcs = new TaskCompletionSource<Result>(TaskCreationOptions.RunContinuationsAsynchronously);

        _rdpUiThread = new Thread(() =>
        {
            try
            {
                // Host the ActiveX RDP client in an un-minimized nearly-invisible window so DWM stays active (60 FPS).
                var form = new Form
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

                var clsid = Type.GetTypeFromProgID("MsTscAx.MsTscAx.10")
                         ?? Type.GetTypeFromProgID("MsTscAx.MsTscAx.9")
                         ?? Type.GetTypeFromCLSID(new Guid("A3BC03A0-041D-42E3-AD22-882B7865C9C5"));

                if (clsid is null)
                {
                    tcs.TrySetResult(Result.Failure("MsTscAx ActiveX control not available on this Windows installation.", "MSTSCAX_MISSING"));
                    return;
                }

                var host = new AxRdpHost(clsid.GUID.ToString("B")) { Dock = DockStyle.Fill };
                form.Controls.Add(host);
                _rdpHostForm = form;

                form.Load += (_, _) =>
                {
                    try
                    {
                        dynamic ocx = host.GetActiveX();
                        _rdpControl = ocx;
                        ocx.Server = "localhost";
                        ocx.DesktopWidth = 1920;
                        ocx.DesktopHeight = 1080;
                        ocx.ColorDepth = 32;

                        // Crucial documented setting: connect seamlessly to current user's native Child Session
                        dynamic advanced = ocx.AdvancedSettings9;
                        advanced.EnableCredSspSupport = true;
                        advanced.AudioRedirectionMode = 0; // Bring to this session (captured by Sunshine inside Seat 2)
                        advanced.AudioCaptureRedirectionMode = true;
                        advanced.RedirectClipboard = true;
                        advanced.RedirectPrinters = false;
                        advanced.RedirectSmartCards = false;
                        advanced.SmartSizing = true;

                        dynamic ext = ocx;
                        ext.set_Property("ConnectToChildSession", true);
                    }
                    catch
                    {
                        // Fallback: try standard ChildSession property name
                        try { _rdpControl!.ConnectToChildSession = true; } catch { }
                    }

                    try
                    {
                        _rdpControl!.Connect();
                        tcs.TrySetResult(Result.Success());
                    }
                    catch (Exception ex)
                    {
                        tcs.TrySetResult(Result.Failure($"Child Session Connect() failed: {ex.Message}", "RDP_CONNECT_FAILED"));
                    }
                };

                Application.Run(form);
            }
            catch (Exception ex)
            {
                tcs.TrySetResult(Result.Failure($"Failed to initialize Child Session host: {ex.Message}", "CHILD_INIT_FAILED"));
            }
        });

        _rdpUiThread.SetApartmentState(ApartmentState.STA);
        _rdpUiThread.IsBackground = true;
        _rdpUiThread.Start();

        var initResult = await tcs.Task.WaitAsync(TimeSpan.FromSeconds(15), ct).ConfigureAwait(false);
        if (!initResult.IsSuccess)
            return initResult;

        // Wait briefly for Windows to assign the Child Session ID
        for (var i = 0; i < 20; i++)
        {
            await Task.Delay(500, ct).ConfigureAwait(false);
            if (FindActiveChildSessionId().HasValue)
                return Result.Success();
        }

        return Result.Success();
    }

    /// <summary>
    /// Spawns <c>TwinSeat.exe --seat</c> directly inside the active Child Session desktop (<c>winsta0\default</c>).
    /// Requires Administrator privileges (<c>WTSQueryUserToken</c>).
    /// </summary>
    public Result LaunchProcessInSession(int sessionId, string exePath, string arguments)
    {
        IntPtr userToken = IntPtr.Zero;
        IntPtr primaryToken = IntPtr.Zero;
        IntPtr envBlock = IntPtr.Zero;

        try
        {
            if (!WTSQueryUserToken((uint)sessionId, out userToken))
            {
                var err = Marshal.GetLastWin32Error();
                return Result.Failure(
                    $"WTSQueryUserToken failed (Win32 error {err}). Ensure TwinSeat runs as Administrator.",
                    "WTS_TOKEN_FAILED");
            }

            if (!DuplicateTokenEx(userToken, TokenAllAccess, IntPtr.Zero, 2 /* SecurityImpersonation */, 1 /* TokenPrimary */, out primaryToken))
                return Result.Failure($"DuplicateTokenEx failed (Win32 error {Marshal.GetLastWin32Error()}).", "TOKEN_DUP_FAILED");

            CreateEnvironmentBlock(out envBlock, primaryToken, false);

            var si = new STARTUPINFOW
            {
                cb = Marshal.SizeOf<STARTUPINFOW>(),
                lpDesktop = @"winsta0\default"
            };

            var cmdLine = $"\"{exePath}\" {arguments}";
            var workDir = Path.GetDirectoryName(exePath);
            var flags = CreateUnicodeEnvironment | CreateNoWindow;

            if (!CreateProcessAsUserW(primaryToken, null, cmdLine, IntPtr.Zero, IntPtr.Zero, false, flags, envBlock, workDir, ref si, out var pi))
                return Result.Failure($"CreateProcessAsUserW failed (Win32 error {Marshal.GetLastWin32Error()}).", "CREATE_PROC_FAILED");

            CloseHandle(pi.hThread);
            CloseHandle(pi.hProcess);
            return Result.Success();
        }
        catch (Exception ex)
        {
            return Result.Failure($"Failed to launch process inside Seat 2: {ex.Message}", "SESSION_LAUNCH_ERROR");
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

            if (_rdpHostForm is { IsDisposed: false })
            {
                try { _rdpHostForm.BeginInvoke(() => _rdpHostForm.Close()); } catch { }
                _rdpHostForm = null;
            }

            var id = FindActiveChildSessionId();
            if (id.HasValue)
                WTSLogoffSession(IntPtr.Zero, (uint)id.Value, false);
        }
        catch
        {
            // Best-effort cleanup
        }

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
        catch
        {
            return Environment.OSVersion.VersionString;
        }
    }

    public void Dispose()
    {
        _ = StopSeat2Async();
    }

    /// <summary>
    /// Minimal <see cref="AxHost"/> wrapper for late-bound MsTscAx ActiveX hosting (no PIA DLL needed).
    /// </summary>
    private sealed class AxRdpHost(string clsid) : AxHost(clsid)
    {
        public object GetActiveX() => GetOcx() ?? throw new InvalidOperationException("MsTscAx OCX instance is null.");
    }
}
