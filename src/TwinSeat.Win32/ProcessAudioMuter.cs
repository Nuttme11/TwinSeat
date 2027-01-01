using System.Runtime.InteropServices;

namespace TwinSeat.Win32;

/// <summary>
/// Mutes <c>TwinSeat.exe</c>'s own WASAPI audio session on Seat 1's physical playback device.
/// Why: <c>MsTscAx</c> (<c>AudioRedirectionMode = 0</c>) creates an isolated <c>Remote Audio</c>
/// endpoint inside Seat 2 so Sunshine/Apollo captures Seat 2 sound cleanly for Moonlight —
/// muting TwinSeat's own in-process playback session on Seat 1 stops that sound from leaking
/// out of Seat 1's physical speakers (zero extra virtual audio drivers required!).
/// </summary>
public static class ProcessAudioMuter
{
    public static int MuteCurrentProcessAudioSessions(bool mute = true)
    {
        var currentPid = (uint)Environment.ProcessId;
        var mutedCount = 0;

        IMMDeviceEnumerator? enumerator = null;
        IMMDevice? speakers = null;
        IAudioSessionManager2? manager = null;
        IAudioSessionEnumerator? sessions = null;

        try
        {
            enumerator = (IMMDeviceEnumerator)new MMDeviceEnumeratorComObject();
            if (enumerator.GetDefaultAudioEndpoint(EDataFlow.eRender, ERole.eMultimedia, out speakers) != 0 || speakers is null)
                return 0;

            var iidManager2 = typeof(IAudioSessionManager2).GUID;
            if (speakers.Activate(ref iidManager2, 0, IntPtr.Zero, out var managerObj) != 0 || managerObj is null)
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
                        pid == currentPid &&
                        control is ISimpleAudioVolume volume)
                    {
                        var ctx = Guid.Empty;
                        if (volume.SetMute(mute, ref ctx) == 0)
                            mutedCount++;
                    }
                }
                catch { }
                finally
                {
                    if (control is not null && Marshal.IsComObject(control))
                        try { Marshal.ReleaseComObject(control); } catch { }
                }
            }
        }
        catch { }
        finally
        {
            if (sessions is not null && Marshal.IsComObject(sessions)) try { Marshal.ReleaseComObject(sessions); } catch { }
            if (manager is not null && Marshal.IsComObject(manager)) try { Marshal.ReleaseComObject(manager); } catch { }
            if (speakers is not null && Marshal.IsComObject(speakers)) try { Marshal.ReleaseComObject(speakers); } catch { }
            if (enumerator is not null && Marshal.IsComObject(enumerator)) try { Marshal.ReleaseComObject(enumerator); } catch { }
        }

        return mutedCount;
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
        [PreserveSig] int EnumAudioEndpoints(EDataFlow dataFlow, uint stateMask, out IntPtr devices);
        [PreserveSig] int GetDefaultAudioEndpoint(EDataFlow dataFlow, ERole role, out IMMDevice endpoint);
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
