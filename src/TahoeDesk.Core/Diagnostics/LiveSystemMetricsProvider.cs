using System;
using System.IO;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;

namespace TahoeDesk.Core.Diagnostics;

public sealed record LiveSystemMetrics(
    int CpuPercent,
    int MemoryPercent,
    double MemoryUsedGb,
    double MemoryTotalGb,
    double DownloadBytesPerSec,
    double UploadBytesPerSec,
    int SystemDriveUsedPercent,
    double SystemDriveFreeGb);

/// <summary>
/// Zero-WMI lightweight live system telemetry collector (GetSystemTimes + GlobalMemoryStatusEx + NetworkInterface).
/// Used only while Desktop Widgets are enabled.
/// </summary>
public sealed class LiveSystemMetricsProvider
{
    private ulong _prevIdle;
    private ulong _prevKernel;
    private ulong _prevUser;
    private bool _hasCpuSample;

    private long _prevRxBytes;
    private long _prevTxBytes;
    private long _prevNetTickMs;
    private bool _hasNetSample;
    private long _lastDiskSampleMs;
    private (int UsedPct, double FreeGb) _cachedDiskSample;

    public LiveSystemMetrics Sample()
    {
        int cpu = SampleCpuPercent();
        var (memPct, memUsedGb, memTotalGb) = SampleMemory();
        var (rxBps, txBps) = SampleNetwork();
        var (diskPct, diskFreeGb) = SampleSystemDrive();
        return new LiveSystemMetrics(cpu, memPct, memUsedGb, memTotalGb, rxBps, txBps, diskPct, diskFreeGb);
    }

    public static string FormatSpeed(double bytesPerSec)
    {
        if (bytesPerSec < 1024) return $"{bytesPerSec:0} B/s";
        if (bytesPerSec < 1024 * 1024) return $"{bytesPerSec / 1024.0:0.0} KB/s";
        return $"{bytesPerSec / (1024.0 * 1024.0):0.00} MB/s";
    }

    private int SampleCpuPercent()
    {
        if (!GetSystemTimes(out FILETIME idleFt, out FILETIME kernelFt, out FILETIME userFt)) return 0;
        ulong idle = ToUInt64(idleFt);
        ulong kernel = ToUInt64(kernelFt);
        ulong user = ToUInt64(userFt);

        if (!_hasCpuSample)
        {
            _prevIdle = idle;
            _prevKernel = kernel;
            _prevUser = user;
            _hasCpuSample = true;
            return 0;
        }

        ulong dIdle = idle - _prevIdle;
        ulong dKernel = kernel - _prevKernel;
        ulong dUser = user - _prevUser;
        _prevIdle = idle;
        _prevKernel = kernel;
        _prevUser = user;

        ulong total = dKernel + dUser;
        if (total == 0) return 0;
        double busy = (double)(total > dIdle ? total - dIdle : 0) / total * 100.0;
        return Math.Clamp((int)Math.Round(busy), 0, 100);
    }

    private static (int Pct, double UsedGb, double TotalGb) SampleMemory()
    {
        var ms = new MEMORYSTATUSEX { dwLength = (uint)Marshal.SizeOf<MEMORYSTATUSEX>() };
        if (!GlobalMemoryStatusEx(ref ms) || ms.ullTotalPhys == 0) return (0, 0, 0);
        double totalGb = ms.ullTotalPhys / (1024.0 * 1024.0 * 1024.0);
        double usedGb = (ms.ullTotalPhys - ms.ullAvailPhys) / (1024.0 * 1024.0 * 1024.0);
        return (Math.Clamp((int)ms.dwMemoryLoad, 0, 100), usedGb, totalGb);
    }

    private (double RxBps, double TxBps) SampleNetwork()
    {
        long rx = 0, tx = 0;
        try
        {
            foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.OperationalStatus != OperationalStatus.Up) continue;
                if (ni.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel) continue;
                var stats = ni.GetIPv4Statistics();
                rx += stats.BytesReceived;
                tx += stats.BytesSent;
            }
        }
        catch { }

        long now = Environment.TickCount64;
        if (!_hasNetSample)
        {
            _prevRxBytes = rx;
            _prevTxBytes = tx;
            _prevNetTickMs = now;
            _hasNetSample = true;
            return (0, 0);
        }

        double dtSec = Math.Max(0.1, (now - _prevNetTickMs) / 1000.0);
        double rxRate = Math.Max(0, (rx - _prevRxBytes) / dtSec);
        double txRate = Math.Max(0, (tx - _prevTxBytes) / dtSec);
        _prevRxBytes = rx;
        _prevTxBytes = tx;
        _prevNetTickMs = now;
        return (rxRate, txRate);
    }

    private (int UsedPct, double FreeGb) SampleSystemDrive()
    {
        long now = Environment.TickCount64;
        if (_lastDiskSampleMs != 0 && (now - _lastDiskSampleMs) < 30_000)
        {
            return _cachedDiskSample;
        }
        try
        {
            string root = Path.GetPathRoot(Environment.SystemDirectory) ?? @"C:\";
            var di = new DriveInfo(root);
            if (!di.IsReady || di.TotalSize <= 0) return (0, 0);
            double freeGb = di.AvailableFreeSpace / (1024.0 * 1024.0 * 1024.0);
            int usedPct = Math.Clamp((int)Math.Round((1.0 - (double)di.AvailableFreeSpace / di.TotalSize) * 100.0), 0, 100);
            _cachedDiskSample = (usedPct, freeGb);
            _lastDiskSampleMs = now;
            return _cachedDiskSample;
        }
        catch
        {
            return _cachedDiskSample;
        }
    }

    private static ulong ToUInt64(FILETIME ft) => ((ulong)ft.dwHighDateTime << 32) | ft.dwLowDateTime;

    [StructLayout(LayoutKind.Sequential)]
    private struct FILETIME { public uint dwLowDateTime; public uint dwHighDateTime; }

    [StructLayout(LayoutKind.Sequential)]
    private struct MEMORYSTATUSEX
    {
        public uint dwLength;
        public uint dwMemoryLoad;
        public ulong ullTotalPhys;
        public ulong ullAvailPhys;
        public ulong ullTotalPageFile;
        public ulong ullAvailPageFile;
        public ulong ullTotalVirtual;
        public ulong ullAvailVirtual;
        public ulong ullAvailExtendedVirtual;
    }

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetSystemTimes(out FILETIME idle, out FILETIME kernel, out FILETIME user);

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GlobalMemoryStatusEx(ref MEMORYSTATUSEX lpBuffer);
}
