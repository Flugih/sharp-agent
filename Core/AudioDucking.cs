namespace SharpAgent.Core;

sealed class AudioDucking : IDisposable
{
    const float DuckLevel = 0.2f;
    readonly Dictionary<string, (Session Control, Volume Volume, float Before, float During)> _sessions = new(StringComparer.Ordinal);
    readonly DispatcherTimer _scan = new() { Interval = TimeSpan.FromMilliseconds(500) };
    bool _disposed;

    internal AudioDucking() => _scan.Tick += (_, _) => Scan();

    internal void Start()
    {
        if (_disposed || _scan.IsEnabled) return;
        Scan();
        _scan.Start();
    }

    void Scan()
    {
        Devices? devices = null;
        DeviceCollection? outputs = null;
        try
        {
            devices = (Devices)new DeviceEnumerator();
            devices.EnumAudioEndpoints(0, 1, out outputs);
            outputs.GetCount(out uint count);
            for (uint i = 0; i < count; i++)
            {
                Device? output = null;
                try { outputs.Item(i, out output); Scan(output); }
                catch (COMException) { }
                finally { Release(output); }
            }
        }
        catch (COMException) { }
        finally
        {
            Release(outputs);
            Release(devices);
        }
    }

    void Scan(Device endpoint)
    {
        object? manager = null;
        Sessions? sessions = null;
        try
        {
            var iid = typeof(SessionManager).GUID;
            endpoint.Activate(ref iid, 23, 0, out manager);
            ((SessionManager)manager).GetSessionEnumerator(out sessions);
            sessions.GetCount(out int count);
            for (int i = 0; i < count; i++)
            {
                object? control = null;
                try
                {
                    sessions.GetSession(i, out control);
                    if (control is not Session session || control is not Volume volume) continue;
                    session.GetState(out int state);
                    if (state != 1) continue;
                    session.GetProcessId(out uint pid);
                    if (pid == Environment.ProcessId) continue;
                    session.GetSessionInstanceIdentifier(out var id);
                    if (_sessions.ContainsKey(id)) continue;
                    volume.GetMasterVolume(out float before);
                    if (before <= 0) continue;
                    float during = before * DuckLevel;
                    volume.SetMasterVolume(during, 0);
                    _sessions.Add(id, (session, volume, before, during));
                    control = null;
                }
                catch (COMException) { }
                finally { Release(control); }
            }
        }
        finally
        {
            Release(sessions);
            Release(manager);
        }
    }

    internal void Stop()
    {
        _scan.Stop();
        foreach (var (session, volume, before, during) in _sessions.Values)
        {
            try
            {
                volume.GetMasterVolume(out float current);
                if (Math.Abs(current - during) < 0.0001f) volume.SetMasterVolume(before, 0);
            }
            catch (COMException) { }
            finally { Release(session); }
        }
        _sessions.Clear();
    }

    public void Dispose()
    {
        _disposed = true;
        Stop();
    }

    static void Release(object? value)
    {
        if (value != null) Marshal.ReleaseComObject(value);
    }

    [ComImport, Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")]
    class DeviceEnumerator { }

    [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface Devices
    {
        void EnumAudioEndpoints(int flow, uint state, out DeviceCollection devices);
    }

    [ComImport, Guid("0BD7A1BE-7A1A-44DB-8397-CC5392387B5E"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface DeviceCollection
    {
        void GetCount(out uint count);
        void Item(uint index, out Device device);
    }

    [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface Device
    {
        void Activate(ref Guid iid, int context, nint parameters, [MarshalAs(UnmanagedType.IUnknown)] out object result);
    }

    [ComImport, Guid("77AA99A0-1BD6-484F-8BC7-2C654C9A9B6F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface SessionManager
    {
        void GetAudioSessionControl(nint guid, uint flags, out nint control);
        void GetSimpleAudioVolume(nint guid, uint flags, out Volume volume);
        void GetSessionEnumerator(out Sessions sessions);
    }

    [ComImport, Guid("E2F5BB11-0570-40CA-ACDD-3AA01277DEE8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface Sessions
    {
        void GetCount(out int count);
        void GetSession(int index, [MarshalAs(UnmanagedType.IUnknown)] out object session);
    }

    [ComImport, Guid("BFB7FF88-7239-4FC9-8FA2-07C950BE9C6D"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface Session
    {
        void GetState(out int state);
        void GetDisplayName(out nint name);
        void SetDisplayName(nint name, nint context);
        void GetIconPath(out nint path);
        void SetIconPath(nint path, nint context);
        void GetGroupingParam(out Guid grouping);
        void SetGroupingParam(ref Guid grouping, nint context);
        void RegisterAudioSessionNotification(nint events);
        void UnregisterAudioSessionNotification(nint events);
        void GetSessionIdentifier(out nint id);
        void GetSessionInstanceIdentifier([MarshalAs(UnmanagedType.LPWStr)] out string id);
        void GetProcessId(out uint pid);
    }

    [ComImport, Guid("87CE5498-68D6-44E5-9215-6DA47EF883D8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface Volume
    {
        void SetMasterVolume(float level, nint context);
        void GetMasterVolume(out float level);
    }
}
