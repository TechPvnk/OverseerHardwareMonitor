using System;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Overseer.Services.Testing;

internal static class WindowsFiles
{
    private const uint ReadAttributes = 0x80;
    private const uint Delete = 0x10000;
    private const uint ReadControl = 0x20000;
    private const uint ShareReadWrite = 3;
    private const uint OpenReparsePoint = 0x00200000;
    private const uint BackupSemantics = 0x02000000;
    private const uint Overlapped = 0x40000000;
    private const uint GenericReadWrite = 0xC0000000;
    private const uint Win32CreateNew = 1;
    private const uint OpenExisting = 3;

    public static Win32Exception Error(string operation)
    {
        int error = Marshal.GetLastWin32Error();
        return new(error, $"{operation} failed (Win32 {error}: {new Win32Exception(error).Message}).");
    }

    public static SafeFileHandle Open(string path, bool directory, bool forDelete = false) =>
        OpenCore(path, ReadAttributes | (forDelete ? Delete : 0) | (directory && forDelete ? ReadControl : 0),
            ShareReadWrite, OpenReparsePoint | (directory ? BackupSemantics : 0));

    public static SafeFileHandle OpenDevice(string path) => OpenCore(path, 0, 7, 0);

    public static SafeFileHandle CreateDataFile(string path) =>
        OpenCore(path, GenericReadWrite, ShareReadWrite, OpenReparsePoint | Overlapped, Win32CreateNew);

    private static SafeFileHandle OpenCore(string path, uint access, uint share, uint flags, uint disposition = OpenExisting)
    {
        SafeFileHandle handle = CreateFile(path, access, share, IntPtr.Zero, disposition, flags, IntPtr.Zero);
        if (!handle.IsInvalid) return handle;
        Win32Exception failure = Error($"Open {path}");
        handle.Dispose();
        throw failure;
    }

    public static SafeFileHandle CreatePrivateDirectory(string path)
    {
        using WindowsIdentity identity = WindowsIdentity.GetCurrent();
        SecurityIdentifier user = identity.User ?? throw new IOException("Unable to identify the Windows user.");
        DirectorySecurity security = new();
        security.SetOwner(user);
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        security.AddAccessRule(new FileSystemAccessRule(user, FileSystemRights.FullControl,
            InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));

        // Create and hold the directory atomically so its name cannot be swapped before it is opened.
        string ntPath = @"\??\" + path[4..];
        IntPtr buffer = Marshal.StringToHGlobalUni(ntPath);
        IntPtr name = Marshal.AllocHGlobal(Marshal.SizeOf<UnicodeString>());
        GCHandle pinned = GCHandle.Alloc(security.GetSecurityDescriptorBinaryForm(), GCHandleType.Pinned);
        try
        {
            Marshal.StructureToPtr(new UnicodeString
            {
                Length = checked((ushort)(ntPath.Length * sizeof(char))),
                MaximumLength = checked((ushort)((ntPath.Length + 1) * sizeof(char))),
                Buffer = buffer
            }, name, false);
            ObjectAttributes attributes = new()
            {
                Length = Marshal.SizeOf<ObjectAttributes>(),
                ObjectName = name,
                Attributes = 0x40, // OBJ_CASE_INSENSITIVE.
                SecurityDescriptor = pinned.AddrOfPinnedObject()
            };
            const uint synchronize = 0x00100000;
            const uint directoryFile = 1;
            const uint synchronousIo = 0x20;
            const uint createNew = 2;
            int status = NtCreateFile(out SafeFileHandle handle, ReadAttributes | Delete | synchronize, ref attributes,
                out _, IntPtr.Zero, 0, ShareReadWrite, createNew, directoryFile | synchronousIo | OpenReparsePoint, IntPtr.Zero, 0);
            if (status >= 0 && !handle.IsInvalid) return handle;
            handle.Dispose();
            throw new Win32Exception((int)RtlNtStatusToDosError(status));
        }
        finally
        {
            pinned.Free();
            Marshal.FreeHGlobal(name);
            Marshal.FreeHGlobal(buffer);
        }
    }

    public static void RequirePath(SafeFileHandle handle, string expected)
    {
        if (!string.Equals(FinalPath(handle).TrimEnd('\\'), expected.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
            throw new IOException("Opened object did not resolve to the selected volume and expected path.");
    }

    internal static void RequireLocalPath(SafeFileHandle handle, string expected)
    {
        string final = FinalPath(handle, 0);
        if (!final.StartsWith(@"\\?\", StringComparison.Ordinal) ||
            !string.Equals(final[4..].TrimEnd('\\'), Path.GetFullPath(expected).TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
            throw new IOException("Journal path redirected through a junction or unsupported location.");
    }

    public static string FinalPath(SafeFileHandle handle, uint volumeNameFormat = 1)
    {
        StringBuilder path = new(512);
        uint length = GetFinalPathNameByHandle(handle, path, (uint)path.Capacity, volumeNameFormat);
        if (length == 0) throw Error("Resolve opened path");
        if (length >= path.Capacity) throw new IOException("The resolved path is too long for this diagnostic.");
        return path.ToString();
    }

    public static void RequireRegular(SafeFileHandle handle, bool directory)
    {
        if (!GetFileInformationByHandle(handle, out FileInformation info)) throw Error("Read file attributes");
        FileAttributes attributes = (FileAttributes)info.Attributes;
        if (directory != attributes.HasFlag(FileAttributes.Directory) ||
            (attributes & (FileAttributes.ReparsePoint | FileAttributes.Device | FileAttributes.Offline |
                FileAttributes.Compressed | FileAttributes.Encrypted | FileAttributes.SparseFile)) != 0 ||
            (!directory && info.NumberOfLinks != 1))
        {
            throw new IOException("Unsafe attributes or unexpected link count for the benchmark path.");
        }
    }

    public static FileIdentity Identity(SafeFileHandle handle)
    {
        if (!GetFileInformationByHandleEx(handle, 18, out FileIdentity identity, Marshal.SizeOf<FileIdentity>()))
            throw Error("Read file identity");
        return identity;
    }

    internal static void RequirePrivateDirectory(SafeFileHandle handle)
    {
        const uint ownerAndDacl = 5;
        uint status = GetSecurityInfo(handle, 1, ownerAndDacl, out _, out _, out _, out _, out IntPtr descriptor);
        if (status != 0) throw new Win32Exception((int)status);
        try
        {
            byte[] securityBytes = new byte[GetSecurityDescriptorLength(descriptor)];
            Marshal.Copy(descriptor, securityBytes, 0, securityBytes.Length);
            var security = new RawSecurityDescriptor(securityBytes, 0);
            using WindowsIdentity current = WindowsIdentity.GetCurrent();
            if (!Equals(security.Owner, current.User) ||
                (security.ControlFlags & ControlFlags.DiscretionaryAclProtected) == 0 ||
                security.DiscretionaryAcl is not { Count: 1 } acl ||
                acl[0] is not CommonAce ace || ace.AceQualifier != AceQualifier.AccessAllowed ||
                !Equals(ace.SecurityIdentifier, current.User))
                throw new IOException("Recovery requires the original private directory owner and ACL.");
        }
        finally { _ = LocalFree(descriptor); }
    }

    public static void RemoveOwned(string path, FileIdentity identity, bool directory)
    {
        using SafeFileHandle handle = Open(path, directory, forDelete: true);
        RequirePath(handle, path);
        RequireRegular(handle, directory);
        if (!Identity(handle).Equals(identity)) throw new IOException("Cleanup refused because the object identity changed.");
        MarkForDeletion(handle);
    }

    public static void MarkForDeletion(SafeFileHandle handle)
    {
        byte delete = 1;
        if (!SetFileInformationByHandle(handle, 4, ref delete, sizeof(byte))) throw Error("Mark owned object for deletion");
    }

    [StructLayout(LayoutKind.Sequential)]
    internal readonly record struct FileIdentity(ulong VolumeSerial, ulong IdLow, ulong IdHigh);
    [StructLayout(LayoutKind.Sequential)]
    private struct UnicodeString
    {
        public ushort Length;
        public ushort MaximumLength;
        public IntPtr Buffer;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct ObjectAttributes
    {
        public int Length;
        public IntPtr RootDirectory;
        public IntPtr ObjectName;
        public uint Attributes;
        public IntPtr SecurityDescriptor;
        public IntPtr SecurityQualityOfService;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct IoStatusBlock
    {
        public IntPtr Status;
        public UIntPtr Information;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct FileInformation
    {
        public uint Attributes;
        public uint CreationLow, CreationHigh, AccessLow, AccessHigh, WriteLow, WriteHigh;
        public uint VolumeSerial, FileSizeHigh, FileSizeLow, NumberOfLinks, FileIndexHigh, FileIndexLow;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFile(string path, uint access, uint share, IntPtr security,
        uint disposition, uint flags, IntPtr template);
    [DllImport("ntdll.dll")]
    private static extern int NtCreateFile(out SafeFileHandle handle, uint access, ref ObjectAttributes attributes,
        out IoStatusBlock status, IntPtr size, uint fileAttributes, uint share, uint disposition, uint options,
        IntPtr extendedAttributes, uint extendedAttributesLength);
    [DllImport("ntdll.dll")]
    private static extern uint RtlNtStatusToDosError(int status);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetFinalPathNameByHandle(SafeFileHandle file, StringBuilder path, uint length, uint flags);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle file, out FileInformation info);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetFileInformationByHandleEx(SafeFileHandle file, uint infoClass, out FileIdentity info, int size);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetFileInformationByHandle(SafeFileHandle file, uint infoClass, ref byte value, int size);
    [DllImport("advapi32.dll")]
    private static extern uint GetSecurityInfo(SafeFileHandle file, int objectType, uint information, out IntPtr owner,
        out IntPtr group, out IntPtr dacl, out IntPtr sacl, out IntPtr descriptor);
    [DllImport("advapi32.dll")]
    private static extern int GetSecurityDescriptorLength(IntPtr descriptor);
    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr memory);
}
