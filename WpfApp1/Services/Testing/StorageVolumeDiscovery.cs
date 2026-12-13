using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json.Serialization;
using Microsoft.Win32.SafeHandles;

namespace Overseer.Services.Testing;

internal sealed record VolumeReport(
    string MountPoint, string VolumeRoot, string Label, string FileSystem, uint LogicalSectorBytes,
    ulong AvailableBytes, bool ReadOnly, bool SupportsAcls, IReadOnlyList<DiskReport> Disks,
    string Mapping, string SmartSource);

internal sealed record DiskReport(uint DiskNumber, string? Model, string? Bus, string? Detail,
    [property: JsonIgnore] string? Serial = null, bool? IncursSeekPenalty = null);

internal static class VolumeDiscovery
{
    public static VolumeReport Get(string selection)
    {
        (string mount, string root) = ResolveMount(selection);
        using SafeFileHandle rootHandle = WindowsFiles.Open(root, directory: true);
        WindowsFiles.RequirePath(rootHandle, root);
        WindowsFiles.RequireRegular(rootHandle, directory: true);

        StringBuilder label = new(261);
        StringBuilder fs = new(64);
        if (!GetVolumeInformation(root, label, label.Capacity, out _, out _, out uint flags, fs, fs.Capacity))
            throw WindowsFiles.Error("Read volume information");
        if (!GetDiskFreeSpace(root, out _, out uint logicalSector, out _, out _))
            throw WindowsFiles.Error("Read logical sector size");

        var (disks, mapping) = MapDisks(root);
        return new(mount, root, label.ToString(), fs.ToString(), logicalSector, AvailableBytes(root),
            (flags & 0x00080000) != 0, (flags & 8) != 0, disks, mapping, "Requires a unique SMART serial match.");
    }

    public static (string Mount, string Root) ResolveMount(string selection)
    {
        if (selection.Length is not (2 or 3) || !char.IsAsciiLetter(selection[0]) ||
            selection[1] != ':' || (selection.Length == 3 && selection[2] != '\\'))
        {
            throw new ArgumentException("Select a local volume by drive letter, for example X:.");
        }

        string mount = char.ToUpperInvariant(selection[0]) + @":\";
        if (GetDriveType(mount) is not (2 or 3))
        {
            throw new IOException("The selected drive is not a mounted local fixed or removable volume.");
        }

        StringBuilder name = new(128);
        if (!GetVolumeNameForVolumeMountPoint(mount, name, name.Capacity))
            throw WindowsFiles.Error("Resolve the selected volume");

        string root = name.ToString();
        if (!IsVolumeRoot(root))
        {
            throw new IOException("Windows did not return a canonical volume root.");
        }

        using SafeFileHandle mountHandle = WindowsFiles.Open(mount, directory: true);
        WindowsFiles.RequirePath(mountHandle, root);
        return (mount, root);
    }

    public static bool IsVolumeRoot(string root)
    {
        const string prefix = @"\\?\Volume{";
        return root.Length == prefix.Length + 38 && root.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) &&
            root.EndsWith(@"}\", StringComparison.Ordinal) && Guid.TryParseExact(root.AsSpan(prefix.Length, 36), "D", out _);
    }

    public static ulong AvailableBytes(string root)
    {
        if (!GetDiskFreeSpaceEx(root, out ulong available, out _, out _))
            throw WindowsFiles.Error("Read caller-available free space");
        return available;
    }

    public static ulong? TotalBytes(string root) =>
        GetDiskFreeSpaceEx(root, out _, out ulong total, out _) ? total : null;

    private static (IReadOnlyList<DiskReport>, string) MapDisks(string root)
    {
        // These handles are for read-only metadata IOCTLs. DiskSpd never receives them.
        try
        {
            using SafeFileHandle volume = WindowsFiles.OpenDevice(root.TrimEnd('\\'));
            byte[] buffer = new byte[4096];
            int returned;
            while (!DeviceIoControl(volume, 0x00560000, null, 0, buffer, buffer.Length, out returned, IntPtr.Zero))
            {
                int error = Marshal.GetLastWin32Error();
                if (error is not (122 or 234) || buffer.Length >= 65536) throw new Win32Exception(error);
                buffer = new byte[buffer.Length * 2];
            }

            const int extentOffset = 8;
            const int extentSize = 24;
            if (returned < extentOffset) throw new IOException("Volume extent data was incomplete.");
            uint count = BinaryPrimitives.ReadUInt32LittleEndian(buffer);
            if (count == 0 || count > (returned - extentOffset) / extentSize)
                throw new IOException("Windows did not return complete disk extents.");

            HashSet<uint> numbers = [];
            for (int i = 0; i < count; i++)
                numbers.Add(BinaryPrimitives.ReadUInt32LittleEndian(buffer.AsSpan(extentOffset + i * extentSize)));

            DiskReport[] disks = numbers.Order().Select(ReadDisk).ToArray();
            return (disks, disks.Length == 1 ? "Single Windows disk number. It may represent a virtual or aggregated device."
                : "Volume spans multiple Windows disk numbers. No single device is attributed to this volume.");
        }
        catch (Exception ex) when (ex is Win32Exception or IOException)
        {
            return (Array.Empty<DiskReport>(), $"Disk extent mapping unavailable: {ex.Message}");
        }
    }

    private static DiskReport ReadDisk(uint number)
    {
        try
        {
            using SafeFileHandle disk = WindowsFiles.OpenDevice($@"\\.\PhysicalDrive{number}");
            byte[] query = new byte[12]; // StorageDeviceProperty, PropertyStandardQuery.
            byte[] descriptor = new byte[4096];
            if (!DeviceIoControl(disk, 0x002D1400, query, query.Length, descriptor, descriptor.Length, out int returned, IntPtr.Zero))
                throw WindowsFiles.Error("Query storage device properties");
            if (returned < 36) throw new IOException("Storage device descriptor was incomplete.");

            string? vendor = ReadDescriptorString(descriptor, returned, 12);
            string? product = ReadDescriptorString(descriptor, returned, 16);
            string? serial = ReadDescriptorString(descriptor, returned, 24);
            string model = string.Join(" ", new[] { vendor, product }.Where(s => !string.IsNullOrWhiteSpace(s)));
            uint bus = BinaryPrimitives.ReadUInt32LittleEndian(descriptor.AsSpan(28));
            BinaryPrimitives.WriteUInt32LittleEndian(query, 7); // StorageDeviceSeekPenaltyProperty.
            bool? seekPenalty = DeviceIoControl(disk, 0x002D1400, query, query.Length, descriptor, descriptor.Length,
                out returned, IntPtr.Zero) && returned >= 9 ? descriptor[8] != 0 : null;
            return new(number, model.Length == 0 ? null : model, BusName(bus), null, serial, seekPenalty);
        }
        catch (Exception ex) when (ex is Win32Exception or IOException)
        {
            return new(number, null, null, ex.Message);
        }
    }

    private static string? ReadDescriptorString(byte[] descriptor, int returned, int fieldOffset)
    {
        uint start = BinaryPrimitives.ReadUInt32LittleEndian(descriptor.AsSpan(fieldOffset));
        if (start == 0 || start >= returned) return null;
        ReadOnlySpan<byte> bytes = descriptor.AsSpan((int)start, returned - (int)start);
        int end = bytes.IndexOf((byte)0);
        return end < 0 ? null : Encoding.ASCII.GetString(bytes[..end]).Trim();
    }

    private static string BusName(uint bus) => bus switch
    {
        0 => "Unknown", 1 => "SCSI", 2 => "ATAPI", 3 => "ATA", 4 => "IEEE 1394", 5 => "SSA",
        6 => "Fibre Channel", 7 => "USB", 8 => "RAID", 9 => "iSCSI", 10 => "SAS", 11 => "SATA",
        12 => "SD", 13 => "MMC", 14 => "Virtual", 15 => "File-backed virtual", 16 => "Storage Spaces",
        17 => "NVMe", 18 => "SCM", 19 => "UFS", _ => $"Windows bus type {bus}"
    };

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern uint GetDriveType(string root);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool GetVolumeNameForVolumeMountPoint(string mount, StringBuilder name, int length);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool GetVolumeInformation(string root, StringBuilder label, int labelSize,
        out uint serial, out uint maxComponentLength, out uint flags, StringBuilder fileSystem, int fileSystemSize);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool GetDiskFreeSpace(string root, out uint sectorsPerCluster, out uint bytesPerSector, out uint freeClusters, out uint totalClusters);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool GetDiskFreeSpaceEx(string root, out ulong available, out ulong total, out ulong free);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool DeviceIoControl(SafeFileHandle handle, uint code, byte[]? input, int inputLength,
        [Out] byte[] output, int outputLength, out int returned, IntPtr overlapped);
}
