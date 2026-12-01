using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using TahoeDesk.Core.MenuEngine;

namespace TahoeDesk.Core.SystemControl;

/// <summary>
/// Lightweight zero-dependency CoreAudio COM adapter supporting master volume/mute,
/// output device enumeration &amp; switching (IPolicyConfig), and per-app audio mixer sessions
/// (IAudioSessionManager2 + ISimpleAudioVolume).
/// </summary>
public sealed class AudioControlService
{
    private const int EDataFlowRender = 0;
    private const int ERoleConsole = 0;
    private const int ERoleMultimedia = 1;
    private const int ERoleCommunications = 2;
    private const uint DEVICE_STATE_ACTIVE = 0x00000001;
    private const uint STGM_READ = 0x00000000;
    private const uint ClsCtxAll = 23;
    private const int AudioSessionStateExpired = 2;

    private static readonly Guid ClsidMMDeviceEnumerator = new("BCDE0395-E52F-467C-8E3D-C4579291692E");
    private static readonly Guid ClsidPolicyConfigClient = new("870AF99C-171D-4F9E-AF0D-E63DF40C2BC9");
    private static readonly Guid IidIAudioEndpointVolume = new("5CDF2C82-841E-4546-9722-0CF74078229A");
    private static readonly Guid IidIAudioSessionManager2 = new("77AA99A0-1BD6-484F-8BC7-2C654C9A9B6F");
    private static readonly Guid PkeyDeviceFriendlyNameFmt = new("A45C254E-DF1C-4EFD-8020-67D146A850E0");
    private const uint PkeyDeviceFriendlyNamePid = 14;

    /// <summary>
    /// Context GUID tagged on volume changes initiated inside Control Center's own slider
    /// so the floating macOS Volume HUD does not redundantly pop over the open Control Center.
    /// </summary>
    public static readonly Guid InternalControlCenterContext = new("7A40E5D1-5C12-4F8B-9A41-92F0C47B6A01");

    private static IMMDeviceEnumerator? CreateEnumerator()
    {
        var type = Type.GetTypeFromCLSID(ClsidMMDeviceEnumerator);
        return type is not null ? Activator.CreateInstance(type) as IMMDeviceEnumerator : null;
    }

    private static IPolicyConfig? CreatePolicyConfig()
    {
        var type = Type.GetTypeFromCLSID(ClsidPolicyConfigClient);
        return type is not null ? Activator.CreateInstance(type) as IPolicyConfig : null;
    }

    public AudioState GetState()
    {
        return WithDefaultEndpoint(vol =>
        {
            vol.GetMasterVolumeLevelScalar(out float scalar);
            vol.GetMute(out bool muted);
            return new AudioState(SystemControlHelpers.ScalarToPercent(scalar), muted, true, []);
        }, AudioState.Unavailable);
    }

    public bool SetVolumePercent(int percent, bool fromControlCenter = false)
    {
        float scalar = SystemControlHelpers.PercentToScalar(percent);
        return WithDefaultEndpoint(vol =>
        {
            Guid ctx = fromControlCenter ? InternalControlCenterContext : Guid.Empty;
            vol.SetMasterVolumeLevelScalar(scalar, ref ctx);
            if (percent > 0)
            {
                vol.SetMute(false, ref ctx);
            }
            return true;
        }, false);
    }

    public AudioState StepVolumePercent(int deltaPercent)
    {
        return WithDefaultEndpoint(vol =>
        {
            vol.GetMasterVolumeLevelScalar(out float curScalar);
            vol.GetMute(out bool muted);
            int curPct = SystemControlHelpers.ScalarToPercent(curScalar);
            int nextPct = SystemControlHelpers.ClampPercent(curPct + deltaPercent);
            Guid ctx = Guid.Empty;
            vol.SetMasterVolumeLevelScalar(SystemControlHelpers.PercentToScalar(nextPct), ref ctx);
            if (nextPct > 0 && muted)
            {
                vol.SetMute(false, ref ctx);
                muted = false;
            }
            return new AudioState(nextPct, muted, true, []);
        }, AudioState.Unavailable);
    }

    public bool ToggleMute(bool fromControlCenter = false)
    {
        return WithDefaultEndpoint(vol =>
        {
            vol.GetMute(out bool muted);
            Guid ctx = fromControlCenter ? InternalControlCenterContext : Guid.Empty;
            vol.SetMute(!muted, ref ctx);
            return true;
        }, false);
    }

    public IReadOnlyList<AudioEndpointInfo> GetOutputDevices()
    {
        var results = new List<AudioEndpointInfo>(4);
        IMMDeviceEnumerator? enumerator = null;
        IMMDevice? defaultDev = null;
        IMMDeviceCollection? collection = null;
        try
        {
            enumerator = CreateEnumerator();
            if (enumerator is null) return results;
            string defaultId = string.Empty;
            if (enumerator.GetDefaultAudioEndpoint(EDataFlowRender, ERoleMultimedia, out defaultDev) == 0 && defaultDev is not null)
            {
                if (defaultDev.GetId(out string? id) == 0 && !string.IsNullOrWhiteSpace(id))
                {
                    defaultId = id;
                }
            }

            if (enumerator.EnumAudioEndpoints(EDataFlowRender, DEVICE_STATE_ACTIVE, out collection) != 0 || collection is null)
            {
                return results;
            }

            if (collection.GetCount(out uint count) != 0) return results;
            for (uint i = 0; i < count; i++)
            {
                IMMDevice? dev = null;
                IPropertyStore? store = null;
                try
                {
                    if (collection.Item(i, out dev) != 0 || dev is null) continue;
                    if (dev.GetId(out string? devId) != 0 || string.IsNullOrWhiteSpace(devId)) continue;

                    string name = devId;
                    if (dev.OpenPropertyStore(STGM_READ, out store) == 0 && store is not null)
                    {
                        var key = new PROPERTYKEY { fmtid = PkeyDeviceFriendlyNameFmt, pid = PkeyDeviceFriendlyNamePid };
                        if (store.GetValue(ref key, out PROPVARIANT pv) == 0)
                        {
                            try
                            {
                                if (pv.vt == 31 /* VT_LPWSTR */ && pv.ptr != 0)
                                {
                                    string? s = Marshal.PtrToStringUni(pv.ptr);
                                    if (!string.IsNullOrWhiteSpace(s)) name = s.Trim();
                                }
                            }
                            finally
                            {
                                PropVariantClear(ref pv);
                            }
                        }
                    }

                    bool isDef = string.Equals(devId, defaultId, StringComparison.OrdinalIgnoreCase);
                    results.Add(new AudioEndpointInfo(devId, name, isDef));
                }
                finally
                {
                    ReleaseCom(store);
                    ReleaseCom(dev);
                }
            }

            return results.OrderByDescending(d => d.IsDefault).ThenBy(d => d.FriendlyName, StringComparer.OrdinalIgnoreCase).ToList();
        }
        catch
        {
            return results;
        }
        finally
        {
            ReleaseCom(collection);
            ReleaseCom(defaultDev);
        }
    }

    public bool SetDefaultOutputDevice(string deviceId)
    {
        if (string.IsNullOrWhiteSpace(deviceId)) return false;
        try
        {
            var policy = CreatePolicyConfig();
            if (policy is null) return false;
            int hr0 = policy.SetDefaultEndpoint(deviceId, ERoleConsole);
            int hr1 = policy.SetDefaultEndpoint(deviceId, ERoleMultimedia);
            int hr2 = policy.SetDefaultEndpoint(deviceId, ERoleCommunications);
            return hr0 == 0 || hr1 == 0 || hr2 == 0;
        }
        catch
        {
            return false;
        }
    }

    public IReadOnlyList<AppAudioSessionInfo> GetAppSessions()
    {
        var byPid = new Dictionary<uint, AppAudioSessionInfo>();
        IMMDeviceEnumerator? enumerator = null;
        IMMDevice? device = null;
        IAudioSessionManager2? mgr = null;
        IAudioSessionEnumerator? sessionEnum = null;
        uint selfPid = (uint)Environment.ProcessId;
        try
        {
            enumerator = CreateEnumerator();
            if (enumerator is null || enumerator.GetDefaultAudioEndpoint(EDataFlowRender, ERoleMultimedia, out device) != 0 || device is null)
            {
                return [];
            }

            Guid iid = IidIAudioSessionManager2;
            if (device.Activate(ref iid, ClsCtxAll, IntPtr.Zero, out object activated) != 0 || activated is not IAudioSessionManager2 manager)
            {
                return [];
            }
            mgr = manager;

            if (mgr.GetSessionEnumerator(out sessionEnum) != 0 || sessionEnum is null) return [];
            if (sessionEnum.GetCount(out int count) != 0 || count <= 0) return [];

            for (int i = 0; i < count; i++)
            {
                IAudioSessionControl? ctrl = null;
                try
                {
                    if (sessionEnum.GetSession(i, out ctrl) != 0 || ctrl is null) continue;
                    if (ctrl.GetState(out int state) == 0 && state == AudioSessionStateExpired) continue;

                    if (ctrl is not IAudioSessionControl2 ctrl2) continue;
                    if (ctrl is not ISimpleAudioVolume simpleVol) continue;

                    bool isSys = ctrl2.IsSystemSoundsSession() == 0;
                    ctrl2.GetProcessId(out uint pid);
                    if (!isSys && (pid == 0 || pid == selfPid)) continue;

                    simpleVol.GetMasterVolume(out float scalar);
                    simpleVol.GetMute(out bool muted);

                    string? exePath = isSys ? null : TryQueryProcessPath(pid);
                    string displayName;
                    if (isSys)
                    {
                        displayName = "系统提示音";
                    }
                    else
                    {
                        string stem = string.IsNullOrWhiteSpace(exePath) ? string.Empty : Path.GetFileNameWithoutExtension(exePath);
                        ctrl.GetDisplayName(out string? rawName);
                        string cleanRaw = (!string.IsNullOrWhiteSpace(rawName) && !rawName.StartsWith("@", StringComparison.Ordinal))
                            ? rawName.Trim()
                            : string.Empty;
                        displayName = FriendlyAppNameResolver.Resolve(stem, cleanRaw, string.Empty);
                        if (string.IsNullOrWhiteSpace(displayName)) displayName = $"应用 ({pid})";
                    }

                    uint key = isSys ? 0u : pid;
                    if (!byPid.ContainsKey(key))
                    {
                        byPid[key] = new AppAudioSessionInfo(
                            key,
                            displayName,
                            exePath,
                            SystemControlHelpers.ScalarToPercent(scalar),
                            muted,
                            isSys);
                    }
                }
                finally
                {
                    ReleaseCom(ctrl);
                }
            }

            return byPid.Values
                .OrderBy(s => s.IsSystemSounds ? 1 : 0)
                .ThenBy(s => s.DisplayName, StringComparer.OrdinalIgnoreCase)
                .Take(8)
                .ToList();
        }
        catch
        {
            return [];
        }
        finally
        {
            ReleaseCom(sessionEnum);
            ReleaseCom(mgr);
            ReleaseCom(device);
        }
    }

    public bool SetAppSessionVolume(uint processId, bool isSystemSounds, int percent)
    {
        float scalar = SystemControlHelpers.PercentToScalar(percent);
        return MutateAppSession(processId, isSystemSounds, vol =>
        {
            Guid ctx = InternalControlCenterContext;
            vol.SetMasterVolume(scalar, ref ctx);
            if (percent > 0) vol.SetMute(false, ref ctx);
        });
    }

    public bool ToggleAppSessionMute(uint processId, bool isSystemSounds)
    {
        return MutateAppSession(processId, isSystemSounds, vol =>
        {
            vol.GetMute(out bool muted);
            Guid ctx = InternalControlCenterContext;
            vol.SetMute(!muted, ref ctx);
        });
    }

    private static bool MutateAppSession(uint processId, bool isSystemSounds, Action<ISimpleAudioVolume> mutator)
    {
        IMMDeviceEnumerator? enumerator = null;
        IMMDevice? device = null;
        IAudioSessionManager2? mgr = null;
        IAudioSessionEnumerator? sessionEnum = null;
        bool any = false;
        try
        {
            enumerator = CreateEnumerator();
            if (enumerator is null || enumerator.GetDefaultAudioEndpoint(EDataFlowRender, ERoleMultimedia, out device) != 0 || device is null)
            {
                return false;
            }

            Guid iid = IidIAudioSessionManager2;
            if (device.Activate(ref iid, ClsCtxAll, IntPtr.Zero, out object activated) != 0 || activated is not IAudioSessionManager2 manager)
            {
                return false;
            }
            mgr = manager;

            if (mgr.GetSessionEnumerator(out sessionEnum) != 0 || sessionEnum is null) return false;
            if (sessionEnum.GetCount(out int count) != 0 || count <= 0) return false;

            for (int i = 0; i < count; i++)
            {
                IAudioSessionControl? ctrl = null;
                try
                {
                    if (sessionEnum.GetSession(i, out ctrl) != 0 || ctrl is null) continue;
                    if (ctrl is not IAudioSessionControl2 ctrl2 || ctrl is not ISimpleAudioVolume simpleVol) continue;
                    bool sys = ctrl2.IsSystemSoundsSession() == 0;
                    ctrl2.GetProcessId(out uint pid);
                    if ((isSystemSounds && sys) || (!isSystemSounds && !sys && pid == processId))
                    {
                        mutator(simpleVol);
                        any = true;
                    }
                }
                finally
                {
                    ReleaseCom(ctrl);
                }
            }
            return any;
        }
        catch
        {
            return any;
        }
        finally
        {
            ReleaseCom(sessionEnum);
            ReleaseCom(mgr);
            ReleaseCom(device);
        }
    }

    private static T WithDefaultEndpoint<T>(Func<IAudioEndpointVolume, T> action, T fallback)
    {
        IMMDeviceEnumerator? enumerator = null;
        IMMDevice? device = null;
        IAudioEndpointVolume? endpoint = null;
        try
        {
            enumerator = CreateEnumerator();
            if (enumerator is null || enumerator.GetDefaultAudioEndpoint(EDataFlowRender, ERoleMultimedia, out device) != 0 || device is null)
            {
                return fallback;
            }

            Guid iid = IidIAudioEndpointVolume;
            if (device.Activate(ref iid, ClsCtxAll, IntPtr.Zero, out object activated) != 0 || activated is not IAudioEndpointVolume vol)
            {
                return fallback;
            }

            endpoint = vol;
            return action(endpoint);
        }
        catch
        {
            return fallback;
        }
        finally
        {
            ReleaseCom(endpoint);
            ReleaseCom(device);
        }
    }

    private static string? TryQueryProcessPath(uint pid)
    {
        nint h = OpenProcess(0x1000 /* PROCESS_QUERY_LIMITED_INFORMATION */, false, pid);
        if (h == 0) return null;
        try
        {
            var sb = new StringBuilder(520);
            int sz = sb.Capacity;
            return QueryFullProcessImageNameW(h, 0, sb, ref sz) ? sb.ToString() : null;
        }
        finally
        {
            CloseHandle(h);
        }
    }

    private static void ReleaseCom(object? obj)
    {
        if (obj is not null && Marshal.IsComObject(obj))
        {
            try { Marshal.ReleaseComObject(obj); } catch { }
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PROPERTYKEY
    {
        public Guid fmtid;
        public uint pid;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PROPVARIANT
    {
        public ushort vt;
        public ushort wReserved1;
        public ushort wReserved2;
        public ushort wReserved3;
        public nint ptr;
        public nint ptr2;
    }

    [ComImport, Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")]
    private class MMDeviceEnumeratorCoClass { }

    [ComImport, Guid("870AF99C-171D-4F9E-AF0D-E63DF40C2BC9")]
    private class PolicyConfigClientCoClass { }

    [ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("A95664D2-9614-4F35-A746-DE8DB63617E6")]
    private interface IMMDeviceEnumerator
    {
        [PreserveSig] int EnumAudioEndpoints(int dataFlow, uint dwStateMask, [MarshalAs(UnmanagedType.Interface)] out IMMDeviceCollection? ppDevices);
        [PreserveSig] int GetDefaultAudioEndpoint(int dataFlow, int role, [MarshalAs(UnmanagedType.Interface)] out IMMDevice? ppEndpoint);
        [PreserveSig] int GetDevice([MarshalAs(UnmanagedType.LPWStr)] string pwstrId, [MarshalAs(UnmanagedType.Interface)] out IMMDevice? ppDevice);
    }

    [ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("0BD7A1BE-7A1A-44DB-8397-CC5392387B5E")]
    private interface IMMDeviceCollection
    {
        [PreserveSig] int GetCount(out uint pcDevices);
        [PreserveSig] int Item(uint nDevice, [MarshalAs(UnmanagedType.Interface)] out IMMDevice? ppDevice);
    }

    [ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("D666063F-1587-4E43-81F1-B948E807363F")]
    private interface IMMDevice
    {
        [PreserveSig] int Activate(ref Guid iid, uint dwClsCtx, IntPtr pActivationParams, [MarshalAs(UnmanagedType.IUnknown)] out object ppInterface);
        [PreserveSig] int OpenPropertyStore(uint stgmAccess, [MarshalAs(UnmanagedType.Interface)] out IPropertyStore? ppProperties);
        [PreserveSig] int GetId([MarshalAs(UnmanagedType.LPWStr)] out string? ppstrId);
    }

    [ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99")]
    private interface IPropertyStore
    {
        [PreserveSig] int GetCount(out uint cProps);
        [PreserveSig] int GetAt(uint iProp, out PROPERTYKEY pkey);
        [PreserveSig] int GetValue(ref PROPERTYKEY key, out PROPVARIANT pv);
    }

    [ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("F8679F50-850A-41CF-9C72-430F290290C8")]
    private interface IPolicyConfig
    {
        [PreserveSig] int GetMixFormat([MarshalAs(UnmanagedType.LPWStr)] string id, out nint ppFormat);
        [PreserveSig] int GetDeviceFormat([MarshalAs(UnmanagedType.LPWStr)] string id, int bDefault, out nint ppFormat);
        [PreserveSig] int ResetDeviceFormat([MarshalAs(UnmanagedType.LPWStr)] string id);
        [PreserveSig] int SetDeviceFormat([MarshalAs(UnmanagedType.LPWStr)] string id, nint pEndpointFormat, nint pMixFormat);
        [PreserveSig] int GetProcessingPeriod([MarshalAs(UnmanagedType.LPWStr)] string id, int bDefault, out long pmftDefault, out long pmftMinimum);
        [PreserveSig] int SetProcessingPeriod([MarshalAs(UnmanagedType.LPWStr)] string id, ref long pmftPeriod);
        [PreserveSig] int GetShareMode([MarshalAs(UnmanagedType.LPWStr)] string id, out nint pMode);
        [PreserveSig] int SetShareMode([MarshalAs(UnmanagedType.LPWStr)] string id, nint pMode);
        [PreserveSig] int GetPropertyValue([MarshalAs(UnmanagedType.LPWStr)] string id, ref PROPERTYKEY key, out PROPVARIANT pv);
        [PreserveSig] int SetPropertyValue([MarshalAs(UnmanagedType.LPWStr)] string id, ref PROPERTYKEY key, ref PROPVARIANT pv);
        [PreserveSig] int SetDefaultEndpoint([MarshalAs(UnmanagedType.LPWStr)] string wszDeviceId, int eRole);
    }

    [ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("5CDF2C82-841E-4546-9722-0CF74078229A")]
    private interface IAudioEndpointVolume
    {
        [PreserveSig] int RegisterControlChangeNotify(IntPtr pNotify);
        [PreserveSig] int UnregisterControlChangeNotify(IntPtr pNotify);
        [PreserveSig] int GetChannelCount(out uint pnChannelCount);
        [PreserveSig] int SetMasterVolumeLevel(float fLevelDB, ref Guid pguidEventContext);
        [PreserveSig] int SetMasterVolumeLevelScalar(float fLevel, ref Guid pguidEventContext);
        [PreserveSig] int GetMasterVolumeLevel(out float pfLevelDB);
        [PreserveSig] int GetMasterVolumeLevelScalar(out float pfLevel);
        [PreserveSig] int SetChannelVolumeLevel(uint nChannel, float fLevelDB, ref Guid pguidEventContext);
        [PreserveSig] int SetChannelVolumeLevelScalar(uint nChannel, float fLevel, ref Guid pguidEventContext);
        [PreserveSig] int GetChannelVolumeLevel(uint nChannel, out float pfLevelDB);
        [PreserveSig] int GetChannelVolumeLevelScalar(uint nChannel, out float pfLevel);
        [PreserveSig] int SetMute([MarshalAs(UnmanagedType.Bool)] bool bMute, ref Guid pguidEventContext);
        [PreserveSig] int GetMute([MarshalAs(UnmanagedType.Bool)] out bool pbMute);
    }

    [ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("77AA99A0-1BD6-484F-8BC7-2C654C9A9B6F")]
    private interface IAudioSessionManager2
    {
        [PreserveSig] int GetAudioSessionControl(nint audioSessionGuid, uint streamFlags, out nint sessionControl);
        [PreserveSig] int GetSimpleAudioVolume(nint audioSessionGuid, uint streamFlags, out nint audioVolume);
        [PreserveSig] int GetSessionEnumerator([MarshalAs(UnmanagedType.Interface)] out IAudioSessionEnumerator? sessionEnum);
    }

    [ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("E2F5BB11-0570-40CA-ACDD-3AA01277DEE8")]
    private interface IAudioSessionEnumerator
    {
        [PreserveSig] int GetCount(out int sessionCount);
        [PreserveSig] int GetSession(int sessionIndex, [MarshalAs(UnmanagedType.Interface)] out IAudioSessionControl? session);
    }

    [ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("F4B1A599-7266-4319-A8CA-E70ACB11E8CD")]
    private interface IAudioSessionControl
    {
        [PreserveSig] int GetState(out int pRetVal);
        [PreserveSig] int GetDisplayName([MarshalAs(UnmanagedType.LPWStr)] out string? pRetVal);
        [PreserveSig] int SetDisplayName([MarshalAs(UnmanagedType.LPWStr)] string value, ref Guid eventContext);
        [PreserveSig] int GetIconPath([MarshalAs(UnmanagedType.LPWStr)] out string? pRetVal);
        [PreserveSig] int SetIconPath([MarshalAs(UnmanagedType.LPWStr)] string value, ref Guid eventContext);
        [PreserveSig] int GetGroupingParam(out Guid pRetVal);
        [PreserveSig] int SetGroupingParam(ref Guid @override, ref Guid eventContext);
        [PreserveSig] int RegisterAudioSessionNotification(nint newNotifications);
        [PreserveSig] int UnregisterAudioSessionNotification(nint newNotifications);
    }

    [ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("BFB7FF88-7239-4FC9-8FA2-07C950BE9C6D")]
    private interface IAudioSessionControl2
    {
        // Inherited IAudioSessionControl slots 3..11
        [PreserveSig] int GetState(out int pRetVal);
        [PreserveSig] int GetDisplayName([MarshalAs(UnmanagedType.LPWStr)] out string? pRetVal);
        [PreserveSig] int SetDisplayName([MarshalAs(UnmanagedType.LPWStr)] string value, ref Guid eventContext);
        [PreserveSig] int GetIconPath([MarshalAs(UnmanagedType.LPWStr)] out string? pRetVal);
        [PreserveSig] int SetIconPath([MarshalAs(UnmanagedType.LPWStr)] string value, ref Guid eventContext);
        [PreserveSig] int GetGroupingParam(out Guid pRetVal);
        [PreserveSig] int SetGroupingParam(ref Guid @override, ref Guid eventContext);
        [PreserveSig] int RegisterAudioSessionNotification(nint newNotifications);
        [PreserveSig] int UnregisterAudioSessionNotification(nint newNotifications);
        // IAudioSessionControl2 slots 12..15
        [PreserveSig] int GetSessionIdentifier([MarshalAs(UnmanagedType.LPWStr)] out string? pRetVal);
        [PreserveSig] int GetSessionInstanceIdentifier([MarshalAs(UnmanagedType.LPWStr)] out string? pRetVal);
        [PreserveSig] int GetProcessId(out uint pRetVal);
        [PreserveSig] int IsSystemSoundsSession();
    }

    [ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("87CE5498-68D6-44E5-9215-6DA47EF883D8")]
    private interface ISimpleAudioVolume
    {
        [PreserveSig] int SetMasterVolume(float fLevel, ref Guid eventContext);
        [PreserveSig] int GetMasterVolume(out float pfLevel);
        [PreserveSig] int SetMute([MarshalAs(UnmanagedType.Bool)] bool bMute, ref Guid eventContext);
        [PreserveSig] int GetMute([MarshalAs(UnmanagedType.Bool)] out bool pbMute);
    }

    [DllImport("ole32.dll")]
    private static extern int PropVariantClear(ref PROPVARIANT pvar);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern nint OpenProcess(uint dwDesiredAccess, [MarshalAs(UnmanagedType.Bool)] bool bInheritHandle, uint dwProcessId);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryFullProcessImageNameW(nint hProcess, uint dwFlags, StringBuilder lpExeName, ref int lpdwSize);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(nint hObject);
}
