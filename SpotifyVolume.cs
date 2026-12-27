using System.Runtime.InteropServices;

namespace SpotifyOverlay;

/// <summary>Spotify's own entry in the Windows volume mixer (0 to 1). Other apps are not touched.</summary>
// shortcut: default output device only, look through all devices if Spotify is routed to another one
static class SpotifyVolume
{
    /// <summary>Null when Spotify has no audio session yet.</summary>
    public static float? Get(HashSet<int> pids)
    {
        float? level = null;
        ForEach(pids, v => level = v.GetMasterVolume());
        return level;
    }

    public static void Set(HashSet<int> pids, float level) => ForEach(pids, v =>
    {
        var none = Guid.Empty;
        v.SetMasterVolume(level, ref none);
    });

    static void ForEach(HashSet<int> pids, Action<ISimpleAudioVolume> action)
    {
        var used = new List<object>();
        T Track<T>(T o) where T : class { used.Add(o); return o; }
        try
        {
            var devices = Track((IMMDeviceEnumerator)new MMDeviceEnumerator());
            var iid = typeof(IAudioSessionManager2).GUID;
            var manager = Track((IAudioSessionManager2)Track(devices.GetDefaultAudioEndpoint(0, 1)).Activate(ref iid, 23, 0));
            var sessions = Track(manager.GetSessionEnumerator());
            for (int i = 0, n = sessions.GetCount(); i < n; i++)
            {
                var s = Track(sessions.GetSession(i));
                if (pids.Contains(s.GetProcessId())) action((ISimpleAudioVolume)s);
            }
        }
        catch (COMException) { } // no output device, or it was unplugged: the next refresh tries again
        finally
        {
            // This runs every second, and the garbage collector is too slow to notice how much Windows memory these hold.
            foreach (object o in used) Marshal.ReleaseComObject(o);
        }
    }

    [ComImport, Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")]
    class MMDeviceEnumerator { }

    [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IMMDeviceEnumerator
    {
        void EnumAudioEndpoints();
        IMMDevice GetDefaultAudioEndpoint(int flow, int role);
    }

    [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IMMDevice
    {
        [return: MarshalAs(UnmanagedType.IUnknown)] object Activate(ref Guid iid, int context, nint parameters);
    }

    // The unused methods hold each COM interface's method order, which must match Windows.
    [ComImport, Guid("77AA99A0-1BD6-484F-8BC7-2C654C9A9B6F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IAudioSessionManager2
    {
        void GetAudioSessionControl();
        void GetSimpleAudioVolume();
        IAudioSessionEnumerator GetSessionEnumerator();
    }

    [ComImport, Guid("E2F5BB11-0570-40CA-ACDD-3AA01277DEE8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IAudioSessionEnumerator
    {
        int GetCount();
        IAudioSessionControl2 GetSession(int index);
    }

    [ComImport, Guid("BFB7FF88-7239-4FC9-8FA2-07C950BE9C6D"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IAudioSessionControl2
    {
        void GetState();
        void GetDisplayName();
        void SetDisplayName();
        void GetIconPath();
        void SetIconPath();
        void GetGroupingParam();
        void SetGroupingParam();
        void RegisterAudioSessionNotification();
        void UnregisterAudioSessionNotification();
        void GetSessionIdentifier();
        void GetSessionInstanceIdentifier();
        int GetProcessId();
    }

    [ComImport, Guid("87CE5498-68D6-44E5-9215-6DA47EF883D8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface ISimpleAudioVolume
    {
        void SetMasterVolume(float level, ref Guid context);
        float GetMasterVolume();
    }
}
