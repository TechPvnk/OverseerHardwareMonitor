using System;
using System.Runtime.InteropServices;

namespace Overseer.Models;

internal static class D3dKmtNative
{
    internal enum QueryAdapterInfoType : uint
    {
        AdapterAddress = 6,
        AdapterType = 15,
        PhysicalAdapterCount = 30,
        NodePerformanceData = 61,
        AdapterPerformanceData = 62,
        AdapterPerformanceDataCaps = 63
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct Luid
    {
        public uint LowPart;
        public int HighPart;

        public static Luid FromInt64(long value) => new()
        {
            LowPart = unchecked((uint)value),
            HighPart = unchecked((int)(value >> 32))
        };
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct OpenAdapterFromLuid
    {
        public Luid AdapterLuid;
        public uint AdapterHandle;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct CloseAdapter
    {
        public uint AdapterHandle;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct QueryAdapterInfo
    {
        public uint AdapterHandle;
        public QueryAdapterInfoType Type;
        public IntPtr PrivateDriverData;
        public uint PrivateDriverDataSize;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct AdapterAddress
    {
        public uint BusNumber;
        public uint DeviceNumber;
        public uint FunctionNumber;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct AdapterType
    {
        public uint Value;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct PhysicalAdapterCount
    {
        public uint Count;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct AdapterPerformanceData
    {
        public uint PhysicalAdapterIndex;
        public ulong MemoryFrequency;
        public ulong MaxMemoryFrequency;
        public ulong MaxMemoryFrequencyOverclocked;
        public ulong MemoryBandwidth;
        public ulong PcieBandwidth;
        public uint FanRpm;
        public uint Power;
        public uint Temperature;
        public byte PowerStateOverride;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct AdapterPerformanceDataCaps
    {
        public uint PhysicalAdapterIndex;
        public ulong MaxMemoryBandwidth;
        public ulong MaxPcieBandwidth;
        public uint MaxFanRpm;
        public uint TemperatureMax;
        public uint TemperatureWarning;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct NodePerformanceData
    {
        public uint NodeOrdinal;
        public uint PhysicalAdapterIndex;
        public ulong Frequency;
        public ulong MaxFrequency;
        public ulong MaxFrequencyOverclocked;
        public uint Voltage;
        public uint VoltageMax;
        public uint VoltageMaxOverclocked;
        public ulong MaxTransitionLatency;
        public ulong Reserved;
    }

    internal sealed class AdapterSession : IDisposable
    {
        private uint _handle;

        private AdapterSession(uint handle)
        {
            _handle = handle;
        }

        public static bool TryOpen(long adapterLuid, out AdapterSession? session, out int status)
        {
            var request = new OpenAdapterFromLuid
            {
                AdapterLuid = Luid.FromInt64(adapterLuid)
            };

            status = D3DKMTOpenAdapterFromLuid(ref request);
            if (status < 0 || request.AdapterHandle == 0)
            {
                session = null;
                return false;
            }

            session = new AdapterSession(request.AdapterHandle);
            return true;
        }

        public bool TryQuery<T>(QueryAdapterInfoType type, ref T data, out int status)
            where T : struct
        {
            int size = Marshal.SizeOf<T>();
            IntPtr buffer = Marshal.AllocHGlobal(size);
            try
            {
                Marshal.StructureToPtr(data, buffer, false);
                var query = new QueryAdapterInfo
                {
                    AdapterHandle = _handle,
                    Type = type,
                    PrivateDriverData = buffer,
                    PrivateDriverDataSize = checked((uint)size)
                };

                status = D3DKMTQueryAdapterInfo(ref query);
                if (status < 0)
                {
                    return false;
                }

                data = Marshal.PtrToStructure<T>(buffer);
                return true;
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
        }

        public void Dispose()
        {
            uint handle = _handle;
            if (handle == 0)
            {
                return;
            }

            _handle = 0;
            var request = new CloseAdapter { AdapterHandle = handle };
            _ = D3DKMTCloseAdapter(ref request);
        }
    }

    [DllImport("gdi32.dll", ExactSpelling = true)]
    private static extern int D3DKMTOpenAdapterFromLuid(ref OpenAdapterFromLuid request);

    [DllImport("gdi32.dll", ExactSpelling = true)]
    private static extern int D3DKMTCloseAdapter(ref CloseAdapter request);

    [DllImport("gdi32.dll", ExactSpelling = true)]
    private static extern int D3DKMTQueryAdapterInfo(ref QueryAdapterInfo request);
}
