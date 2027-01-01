using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace TwinSeat.Win32;

/// <summary>
/// Mutes <c>TwinSeat.exe</c>'s own WASAPI audio session on <b>every active</b> Seat 1 render endpoint
/// (not just the default one — fixes cases where Windows routes <c>MsTscAx</c> sound to a headset or HDMI).
/// Also enumerates active playback devices so the user can configure <c>audio_sink</c> (e.g. VB-CABLE).
/// </summary>
public static class ProcessAudioMuter
{
    private const uint DeviceStateActive = 0x00000001;

    public static int MuteCurrentProcessAudioSessions(bool mute = true)
    {
        var currentPid = (uint)Environment.ProcessId;
        var mutedCount = 0;

        IMMDeviceEnumerator? enumerator = null;
        IMMDeviceCollection? collection = null;

        try
        {
            enumerator = (IMMDeviceEnumerator)new MMDeviceEnumeratorComObject();
            if (enumerator.EnumAudioEndpoints(EDataFlow.eRender, DeviceStateActive, out collection) == 0 && collection is not null)
            {
                if (collection.GetCount(out var deviceCount) == 0)
                {
                    for (uint d = 0; d < deviceCount; d++)
                    {
                        IMMDevice? device = null;
                        try
                        {
                            if (collection.Item(d, out device) == 0 && device is not null)
                                mutedCount += MuteOnDevice(device, currentPid, mute);
                        }
                        catch { }
                        finally
                        {
                            ReleaseCom(device);
                        }
                    }
                }
            }
            else if (enumerator.GetDefaultAudioEndpoint(EDataFlow.eRender, ERole.eMultimedia, out var defaultDev) == 0 && defaultDev is not null)
            {
                try { mutedCount += MuteOnDevice(defaultDev, currentPid, mute); }
                finally { ReleaseCom(defaultDev); }
            }
        }
        catch { }
        finally
        {
            ReleaseCom(collection);
            ReleaseCom(enumerator);
        }

        return mutedCount;
    }

    /// <summary>
    /// Lists friendly names of active Windows playback endpoints (e.g. Realtek, VB-CABLE, Steam Streaming Speakers).
    /// Reads the documented MMDevices registry store to stay fast and COM-crash-free.
    /// </summary>
    public static IReadOnlyList<string> ListActivePlaybackDeviceNames()
    {
        var names = new List<string>();
        try
        {
            using var root = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\MMDevices\Audio\Render", writable: false);
            if (root is null) return names;

            foreach (var subName in root.GetSubKeyNames())
            {
                try
                {
                    using var devKey = root.OpenSubKey(subName, writable: false);
                    if (devKey?.GetValue("DeviceState") is not int state || state != 1)
                        continue;

                    using var props = devKey.OpenSubKey("Properties", writable: false);
                    var friendly = props?.GetValue("{a45c254e-df1c-4efd-8020-67d146a850e0},2")?.ToString();
                    var adapter = props?.GetValue("{b3f8fa53-0004-438e-9003-51a46e139bfc},6")?.ToString();
                    var label = !string.IsNullOrWhiteSpace(friendly) && !string.IsNullOrWhiteSpace(adapter)
                        ? $"{friendly} ({adapter})"
                        : (friendly ?? adapter);

                    if (!string.IsNullOrWhiteSpace(label) && !names.Contains(label, StringComparer.OrdinalIgnoreCase))
                        names.Add(label);
                }
                catch { }
            }
        }
        catch { }

        names.Sort(StringComparer.OrdinalIgnoreCase);
        return names;
    }

    private static int MuteOnDevice(IMMDevice device, uint targetPid, bool mute)
    {
        var muted = 0;
        IAudioSessionManager2? manager = null;
        IAudioSessionEnumerator? sessions = null;

        try
        {
            var iidManager2 = typeof(IAudioSessionManager2).GUID;
            if (device.Activate(ref iidManager2, 0, IntPtr.Zero, out var managerObj) != 0 || managerObj is null)
                return 0;

            manager = (IAudioSessionManager2)managerObj;
            if (manager.GetSessionEnumerator(out sessions) != 0 || sessions is null)
                return 0;

            if (sessions.GetCount(out var count) != 0)
                return 0;

            for (var i = 0; i < count; i++)
            {
                IAudioSessionControl? control = null;
                try
                {
                    if (sessions.GetSession(i, out control) != 0 || control is null)
                        continue;

                    if (control is IAudioSessionControl2 control2 &&
                        control2.GetProcessId(out var pid) == 0 &&
                        pid == targetPid &&
                        control is ISimpleAudioVolume volume)
                    {
                        var ctx = Guid.Empty;
                        if (volume.SetMute(mute, ref ctx) == 0)
                            muted++;
                    }
                }
                catch { }
                finally
                {
                    ReleaseCom(control);
                }
            }
        }
        catch { }
        finally
        {
            ReleaseCom(sessions);
            ReleaseCom(manager);
        }

        return muted;
    }

    private static void ReleaseCom(object? obj)
    {
        if (obj is not null && Marshal.IsComObject(obj))
            try { Marshal.ReleaseComObject(obj); } catch { }
    }

    [ComImport]
    [Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")]
    private class MMDeviceEnumeratorComObject { }

    private enum EDataFlow { eRender = 0, eCapture = 1, eAll = 2 }
    private enum ERole { eConsole = 0, eMultimedia = 1, eCommunications = 2 }

    [ComImport]
    [Guid("A95664D2-9614-4F35-A746-DE8DB63617E6")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDeviceEnumerator
    {
        [PreserveSig] int EnumAudioEndpoints(EDataFlow dataFlow, uint stateMask, out IMMDeviceCollection ppDevices);
        [PreserveSig] int GetDefaultAudioEndpoint(EDataFlow dataFlow, ERole role, out IMMDevice endpoint);
    }

    [ComImport]
    [Guid("0BD7A1BE-7A1A-44DB-8397-CC5392387B5E")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDeviceCollection
    {
        [PreserveSig] int GetCount(out uint pcDevices);
        [PreserveSig] int Item(uint nDevice, out IMMDevice ppDevice);
    }

    [ComImport]
    [Guid("D666063F-1587-4E43-81F1-B948E807363F")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDevice
    {
        [PreserveSig] int Activate(ref Guid iid, uint dwClsCtx, IntPtr pActivationParams, [MarshalAs(UnmanagedType.IUnknown)] out object ppInterface);
    }

    [ComImport]
    [Guid("77AA99F0-1F6C-4F42-99EA-8313761A09F0")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioSessionManager2
    {
        [PreserveSig] int GetAudioSessionControl(ref Guid audioSessionGuid, uint streamFlags, out IAudioSessionControl sessionControl);
        [PreserveSig] int GetSimpleAudioVolume(ref Guid audioSessionGuid, uint streamFlags, out ISimpleAudioVolume audioVolume);
        [PreserveSig] int GetSessionEnumerator(out IAudioSessionEnumerator sessionEnum);
    }

    [ComImport]
    [Guid("E2F5BB11-BF70-4B92-852E-2B7E559C6893")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioSessionEnumerator
    {
        [PreserveSig] int GetCount(out int sessionCount);
        [PreserveSig] int GetSession(int sessionIndex, out IAudioSessionControl session);
    }

    [ComImport]
    [Guid("F4B1A598-7269-43E5-A6CA-B7A8C8899F4E")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioSessionControl
    {
        [PreserveSig] int GetState(out int pRetVal);
        [PreserveSig] int GetDisplayName([MarshalAs(UnmanagedType.LPWStr)] out string pRetVal);
        [PreserveSig] int SetDisplayName([MarshalAs(UnmanagedType.LPWStr)] string value, ref Guid eventContext);
        [PreserveSig] int GetIconPath([MarshalAs(UnmanagedType.LPWStr)] out string pRetVal);
        [PreserveSig] int SetIconPath([MarshalAs(UnmanagedType.LPWStr)] string value, ref Guid eventContext);
        [PreserveSig] int GetGroupingParam(out Guid pRetVal);
        [PreserveSig] int SetGroupingParam(ref Guid @override, ref Guid eventContext);
        [PreserveSig] int RegisterAudioSessionNotification(IntPtr newNotifications);
        [PreserveSig] int UnregisterAudioSessionNotification(IntPtr newNotifications);
    }

    [ComImport]
    [Guid("BFB7FF88-7239-4FC9-8FA2-07C950BE9C6D")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioSessionControl2 : IAudioSessionControl
    {
        [PreserveSig] new int GetState(out int pRetVal);
        [PreserveSig] new int GetDisplayName([MarshalAs(UnmanagedType.LPWStr)] out string pRetVal);
        [PreserveSig] new int SetDisplayName([MarshalAs(UnmanagedType.LPWStr)] string value, ref Guid eventContext);
        [PreserveSig] new int GetIconPath([MarshalAs(UnmanagedType.LPWStr)] out string pRetVal);
        [PreserveSig] new int SetIconPath([MarshalAs(UnmanagedType.LPWStr)] string value, ref Guid eventContext);
        [PreserveSig] new int GetGroupingParam(out Guid pRetVal);
        [PreserveSig] new int SetGroupingParam(ref Guid @override, ref Guid eventContext);
        [PreserveSig] new int RegisterAudioSessionNotification(IntPtr newNotifications);
        [PreserveSig] new int UnregisterAudioSessionNotification(IntPtr newNotifications);
        [PreserveSig] int GetSessionIdentifier([MarshalAs(UnmanagedType.LPWStr)] out string pRetVal);
        [PreserveSig] int GetSessionInstanceIdentifier([MarshalAs(UnmanagedType.LPWStr)] out string pRetVal);
        [PreserveSig] int GetProcessId(out uint pRetVal);
        [PreserveSig] int IsSystemSoundsSession();
        [PreserveSig] int SetDuckingPreference([MarshalAs(UnmanagedType.Bool)] bool optOut);
    }

    [ComImport]
    [Guid("87CE5498-6826-48BA-A911-09D7371E73AB")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface ISimpleAudioVolume
    {
        [PreserveSig] int SetMasterVolume(float fLevel, ref Guid eventContext);
        [PreserveSig] int GetMasterVolume(out float pfLevel);
        [PreserveSig] int SetMute([MarshalAs(UnmanagedType.Bool)] bool bMute, ref Guid eventContext);
        [PreserveSig] int GetMute([MarshalAs(UnmanagedType.Bool)] out bool pbMute);
    }
}
