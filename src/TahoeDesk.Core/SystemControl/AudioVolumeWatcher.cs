using System;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

namespace TahoeDesk.Core.SystemControl;

/// <summary>
/// Event-driven CoreAudio master volume &amp; mute watcher (0% idle CPU).
/// Runs COM initialization and rebinding strictly off the UI STA thread and never invokes
/// CoreAudio synchronously inside IMMNotificationClient callbacks (preventing MMDevApi deadlocks).
/// </summary>
public sealed class AudioVolumeWatcher : IDisposable
{
    private const int EDataFlowRender = 0;
    private const int ERoleConsole = 0;
    private const int ERoleMultimedia = 1;
    private const uint ClsCtxAll = 23;
    private static readonly Guid ClsidMMDeviceEnumerator = new("BCDE0395-E52F-467C-8E3D-C4579291692E");
    private static readonly Guid IidIAudioEndpointVolume = new("5CDF2C82-841E-4546-9722-0CF74078229A");

    private readonly object _gate = new();
    private IMMDeviceEnumerator? _enumerator;
    private IMMDevice? _activeDevice;
    private IAudioEndpointVolume? _endpointVolume;
    private VolumeCallbackImpl? _volumeCallback;
    private DeviceNotificationImpl? _deviceCallback;
    private int _rebindVersion;
    private bool _started;
    private bool _disposed;

    public event Action<int, bool, Guid>? VolumeChanged;

    public void Start()
    {
        lock (_gate)
        {
            if (_disposed || _started) return;
            _started = true;
        }

        // Initialize on an MTA threadpool thread so COM callbacks never marshal onto the WPF STA UI thread!
        _ = Task.Run(InitializeOnMta);
    }

    private void InitializeOnMta()
    {
        lock (_gate)
        {
            if (_disposed || _enumerator is not null) return;
            try
            {
                var enumType = Type.GetTypeFromCLSID(ClsidMMDeviceEnumerator);
                _enumerator = enumType is not null ? Activator.CreateInstance(enumType) as IMMDeviceEnumerator : null;
                if (_enumerator is null) return;
                _volumeCallback = new VolumeCallbackImpl(OnVolumeNotify);
                _deviceCallback = new DeviceNotificationImpl(ScheduleRebind);
                _enumerator.RegisterEndpointNotificationCallback(_deviceCallback);
                AttachDefaultEndpointLocked();
            }
            catch
            {
                CleanupLocked();
            }
        }
    }

    private void ScheduleRebind()
    {
        if (_disposed) return;
        int version = Interlocked.Increment(ref _rebindVersion);

        // CRITICAL: Never call IMMDeviceEnumerator / IAudioEndpointVolume synchronously inside
        // IMMNotificationClient::OnDefaultDeviceChanged — CoreAudio holds its internal lock during
        // the callback, so synchronous UnregisterControlChangeNotify deadlocks MMDevApi!
        // Coalesce Console/Multimedia/Communications bursts with a tiny 50ms settle delay on MTA.
        _ = Task.Run(async () =>
        {
            await Task.Delay(50).ConfigureAwait(false);
            if (_disposed || version != Volatile.Read(ref _rebindVersion)) return;
            lock (_gate)
            {
                if (_disposed || _enumerator is null || version != Volatile.Read(ref _rebindVersion)) return;
                DetachEndpointLocked();
                AttachDefaultEndpointLocked();
            }
        });
    }

    private void AttachDefaultEndpointLocked()
    {
        if (_enumerator is null || _volumeCallback is null) return;
        try
        {
            if (_enumerator.GetDefaultAudioEndpoint(EDataFlowRender, ERoleMultimedia, out _activeDevice) != 0 || _activeDevice is null)
            {
                return;
            }

            Guid iid = IidIAudioEndpointVolume;
            if (_activeDevice.Activate(ref iid, ClsCtxAll, IntPtr.Zero, out object activated) != 0
                || activated is not IAudioEndpointVolume vol)
            {
                _activeDevice = null;
                return;
            }

            _endpointVolume = vol;
            _endpointVolume.RegisterControlChangeNotify(_volumeCallback);
        }
        catch
        {
            DetachEndpointLocked();
        }
    }

    private void DetachEndpointLocked()
    {
        if (_endpointVolume is not null && _volumeCallback is not null)
        {
            try { _endpointVolume.UnregisterControlChangeNotify(_volumeCallback); } catch { }
        }
        // Do NOT call Marshal.ReleaseComObject on shared in-proc CoreAudio RCWs (IMMDevice / IAudioEndpointVolume),
        // because AudioControlService may concurrently hold the same RCW; let GC finalize safely.
        _endpointVolume = null;
        _activeDevice = null;
    }

    private void OnVolumeNotify(nint pNotify)
    {
        if (_disposed || pNotify == 0) return;
        try
        {
            var data = Marshal.PtrToStructure<AUDIO_VOLUME_NOTIFICATION_DATA>(pNotify);
            int pct = SystemControlHelpers.ScalarToPercent(data.fMasterVolume);
            bool muted = data.bMuted != 0;
            VolumeChanged?.Invoke(pct, muted, data.guidEventContext);
        }
        catch { }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            CleanupLocked();
        }
    }

    private void CleanupLocked()
    {
        DetachEndpointLocked();
        if (_enumerator is not null && _deviceCallback is not null)
        {
            try { _enumerator.UnregisterEndpointNotificationCallback(_deviceCallback); } catch { }
        }
        _enumerator = null;
        _volumeCallback = null;
        _deviceCallback = null;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct AUDIO_VOLUME_NOTIFICATION_DATA
    {
        public Guid guidEventContext;
        public int bMuted;
        public float fMasterVolume;
        public uint nChannels;
        public float afChannelVolumes;
    }

    private sealed class VolumeCallbackImpl(Action<nint> onNotify) : IAudioEndpointVolumeCallback
    {
        public int OnNotify(nint pNotify)
        {
            onNotify(pNotify);
            return 0;
        }
    }

    private sealed class DeviceNotificationImpl(Action onDefaultChanged) : IMMNotificationClient
    {
        public int OnDeviceStateChanged(string deviceId, uint newState) => 0;
        public int OnDeviceAdded(string pwstrDeviceId) => 0;
        public int OnDeviceRemoved(string deviceId) => 0;
        public int OnDefaultDeviceChanged(int flow, int role, string defaultDeviceId)
        {
            if (flow == EDataFlowRender && (role == ERoleMultimedia || role == ERoleConsole))
            {
                onDefaultChanged();
            }
            return 0;
        }
        public int OnPropertyValueChanged(string pwstrDeviceId, PROPERTYKEY key) => 0;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PROPERTYKEY
    {
        public Guid fmtid;
        public uint pid;
    }

    [ComImport, Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")]
    private class MMDeviceEnumeratorCoClass { }

    [ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("A95664D2-9614-4F35-A746-DE8DB63617E6")]
    private interface IMMDeviceEnumerator
    {
        [PreserveSig] int EnumAudioEndpoints(int dataFlow, uint dwStateMask, out nint ppDevices);
        [PreserveSig] int GetDefaultAudioEndpoint(int dataFlow, int role, [MarshalAs(UnmanagedType.Interface)] out IMMDevice? ppEndpoint);
        [PreserveSig] int GetDevice([MarshalAs(UnmanagedType.LPWStr)] string pwstrId, [MarshalAs(UnmanagedType.Interface)] out IMMDevice? ppDevice);
        [PreserveSig] int RegisterEndpointNotificationCallback([MarshalAs(UnmanagedType.Interface)] IMMNotificationClient pClient);
        [PreserveSig] int UnregisterEndpointNotificationCallback([MarshalAs(UnmanagedType.Interface)] IMMNotificationClient pClient);
    }

    [ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("D666063F-1587-4E43-81F1-B948E807363F")]
    private interface IMMDevice
    {
        [PreserveSig] int Activate(ref Guid iid, uint dwClsCtx, IntPtr pActivationParams, [MarshalAs(UnmanagedType.IUnknown)] out object ppInterface);
    }

    [ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("5CDF2C82-841E-4546-9722-0CF74078229A")]
    private interface IAudioEndpointVolume
    {
        [PreserveSig] int RegisterControlChangeNotify([MarshalAs(UnmanagedType.Interface)] IAudioEndpointVolumeCallback pNotify);
        [PreserveSig] int UnregisterControlChangeNotify([MarshalAs(UnmanagedType.Interface)] IAudioEndpointVolumeCallback pNotify);
    }

    [ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("657804FA-D6AD-4496-8A60-352752AF4F89")]
    private interface IAudioEndpointVolumeCallback
    {
        [PreserveSig] int OnNotify(nint pNotify);
    }

    [ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("7991EEC9-7E89-4D85-8390-6C703CEC60C0")]
    private interface IMMNotificationClient
    {
        [PreserveSig] int OnDeviceStateChanged([MarshalAs(UnmanagedType.LPWStr)] string deviceId, uint newState);
        [PreserveSig] int OnDeviceAdded([MarshalAs(UnmanagedType.LPWStr)] string pwstrDeviceId);
        [PreserveSig] int OnDeviceRemoved([MarshalAs(UnmanagedType.LPWStr)] string deviceId);
        [PreserveSig] int OnDefaultDeviceChanged(int flow, int role, [MarshalAs(UnmanagedType.LPWStr)] string defaultDeviceId);
        [PreserveSig] int OnPropertyValueChanged([MarshalAs(UnmanagedType.LPWStr)] string pwstrDeviceId, PROPERTYKEY key);
    }
}
