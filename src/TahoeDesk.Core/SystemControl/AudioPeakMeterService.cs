using System;
using System.Runtime.InteropServices;

namespace TahoeDesk.Core.SystemControl;

/// <summary>
/// Ultra-lightweight CoreAudio IAudioMeterInformation reader (no loopback buffers, ~0% CPU)
/// for driving real-time beat-reactive spectrum bars in the Dynamic Island.
/// </summary>
public sealed class AudioPeakMeterService
{
    private const int eRender = 0;
    private const int eMultimedia = 1;
    private const uint CLSCTX_ALL = 0x17;
    private static readonly Guid CLSID_MMDeviceEnumerator = new("BCDE0395-E52F-467C-8E3D-C4579291692E");
    private static readonly Guid IID_IAudioMeterInformation = new("C02216F6-8C67-4B5B-9D00-D008E73E0064");

    private IMMDeviceEnumerator? _enumerator;
    private IAudioMeterInformation? _meter;
    private long _lastBindAttemptMs;

    public float GetPeakLevel()
    {
        try
        {
            if (_meter is null)
            {
                long now = Environment.TickCount64;
                if (now - _lastBindAttemptMs < 2000) return 0f;
                _lastBindAttemptMs = now;
                BindDefaultDevice();
            }

            if (_meter is not null && _meter.GetPeakValue(out float peak) == 0)
            {
                return Math.Clamp(peak, 0f, 1f);
            }
            _meter = null;
        }
        catch
        {
            _meter = null;
        }

        return 0f;
    }

    public void ResetDevice()
    {
        if (_meter is not null)
        {
            try { Marshal.ReleaseComObject(_meter); } catch { }
            _meter = null;
        }
        if (_enumerator is not null)
        {
            try { Marshal.ReleaseComObject(_enumerator); } catch { }
            _enumerator = null;
        }
    }

    private void BindDefaultDevice()
    {
        IMMDevice? device = null;
        try
        {
            if (_enumerator is null)
            {
                var type = Type.GetTypeFromCLSID(CLSID_MMDeviceEnumerator);
                if (type is null) return;
                _enumerator = Activator.CreateInstance(type) as IMMDeviceEnumerator;
            }
            if (_enumerator is null) return;

            if (_enumerator.GetDefaultAudioEndpoint(eRender, eMultimedia, out device) == 0 && device is not null)
            {
                Guid iid = IID_IAudioMeterInformation;
                if (device.Activate(ref iid, CLSCTX_ALL, nint.Zero, out var obj) == 0 && obj is IAudioMeterInformation meter)
                {
                    _meter = meter;
                }
            }
        }
        catch
        {
            _meter = null;
        }
        finally
        {
            if (device is not null)
            {
                try { Marshal.ReleaseComObject(device); } catch { }
            }
        }
    }

    [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDeviceEnumerator
    {
        int EnumAudioEndpoints(int dataFlow, uint dwStateMask, out nint ppDevices);
        int GetDefaultAudioEndpoint(int dataFlow, int role, out IMMDevice ppEndpoint);
    }

    [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDevice
    {
        int Activate(ref Guid iid, uint dwClsCtx, nint pActivationParams, [MarshalAs(UnmanagedType.IUnknown)] out object ppInterface);
    }

    [ComImport, Guid("C02216F6-8C67-4B5B-9D00-D008E73E0064"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioMeterInformation
    {
        int GetPeakValue(out float pfPeak);
    }
}
