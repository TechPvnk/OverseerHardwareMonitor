using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32.SafeHandles;

namespace Overseer.Services.Testing;

internal sealed class StorageVolumeChangedException(string message, Exception? inner = null) : IOException(message, inner);

internal sealed class StorageTestFile
{
    internal const ulong FreeSpaceReserve = 256 * (ulong)StorageBenchmarkProfile.MiB;
    private readonly VolumeReport _volume;
    private readonly Guid _id = Guid.NewGuid();
    private readonly long _fileBytes;
    private SafeFileHandle? _directoryHandle;
    private FileStream? _file;
    private WindowsFiles.FileIdentity? _fileId;
    private StorageRecoveryLease? _recovery;
    private bool _fileCreated;

    internal StorageTestFile(VolumeReport volume, long fileBytes)
    {
        if (!VolumeDiscovery.IsVolumeRoot(volume.VolumeRoot)) throw new ArgumentException("Invalid volume GUID path.");
        if (fileBytes < 0 || fileBytes > 4096L * StorageBenchmarkProfile.MiB || fileBytes % StorageBenchmarkProfile.MiB != 0)
            throw new ArgumentOutOfRangeException(nameof(fileBytes));
        _volume = volume;
        _fileBytes = fileBytes;
    }

    public string SessionDirectory => DirectoryFor(_volume.VolumeRoot, _id);
    public string Target => SessionDirectory + "\\benchmark.bin";

    internal static string DirectoryFor(string volumeRoot, Guid id) => volumeRoot + "Overseer-Storage-" + id.ToString("N");

    public async Task PrepareAsync(IEnumerable<int> blockSizes, CancellationToken token, bool createRecoveryRecord)
    {
        RequireSelectedMount(_volume.MountPoint, _volume.VolumeRoot);
        if (_volume.ReadOnly || !_volume.SupportsAcls || _volume.FileSystem is not ("NTFS" or "ReFS"))
            throw new IOException("Benchmarking requires a writable NTFS or ReFS volume with persistent ACLs.");
        uint sector = _volume.LogicalSectorBytes;
        if (sector == 0 || _fileBytes % sector != 0 || blockSizes.Any(size => size <= 0 || size % sector != 0))
            throw new IOException("Test size and workload blocks must align with the volume's logical sectors.");
        if (_fileBytes > 0 && VolumeDiscovery.AvailableBytes(_volume.VolumeRoot) < (ulong)_fileBytes + FreeSpaceReserve)
            throw new StorageInsufficientSpaceException("The volume needs room for the test file plus a 256 MiB reserve.");

        token.ThrowIfCancellationRequested();
        _directoryHandle = WindowsFiles.CreatePrivateDirectory(SessionDirectory);
        WindowsFiles.RequirePath(_directoryHandle, SessionDirectory);
        WindowsFiles.RequireRegular(_directoryHandle, directory: true);
        if (createRecoveryRecord)
        {
            _recovery = StorageRecoveryLease.Create(_id, _volume.VolumeRoot, WindowsFiles.Identity(_directoryHandle));
        }

        SafeFileHandle created = WindowsFiles.CreateDataFile(Target);
        _fileCreated = true;
        try
        {
            WindowsFiles.RequirePath(created, Target);
            _fileId = WindowsFiles.Identity(created);
            WindowsFiles.RequireRegular(created, directory: false);
            _recovery?.RecordFile(_fileId.Value);
            _file = new FileStream(created, FileAccess.ReadWrite, bufferSize: 64 * 1024, isAsync: true);
        }
        catch
        {
            created.Dispose();
            throw;
        }

        if (_fileBytes > 0)
        {
            byte[] data = new byte[StorageBenchmarkProfile.MiB];
            for (long offset = 0; offset < _fileBytes; offset += data.Length)
            {
                token.ThrowIfCancellationRequested();
                if (offset > 0 && offset % (64L * data.Length) == 0 &&
                    VolumeDiscovery.AvailableBytes(_volume.VolumeRoot) < (ulong)(_fileBytes - offset) + FreeSpaceReserve)
                    throw new StorageInsufficientSpaceException("Available space dropped below the reserve during preparation.");
                RandomNumberGenerator.Fill(data);
                await _file.WriteAsync(data, token).ConfigureAwait(false);
            }
            await _file.FlushAsync(token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            _file.Flush(flushToDisk: true);
        }
        token.ThrowIfCancellationRequested();
        GetVerifiedTarget(_fileBytes);
    }

    public string GetVerifiedTarget(long expectedBytes)
    {
        if (_directoryHandle is null || _directoryHandle.IsClosed || _file is null || _fileId is null)
            throw new InvalidOperationException("The benchmark target has not been prepared.");
        RequireSelectedMount(_volume.MountPoint, _volume.VolumeRoot);
        WindowsFiles.RequirePath(_directoryHandle, SessionDirectory);
        WindowsFiles.RequireRegular(_directoryHandle, directory: true);
        WindowsFiles.RequirePath(_file.SafeFileHandle, Target);
        WindowsFiles.RequireRegular(_file.SafeFileHandle, directory: false);
        if (expectedBytes != _fileBytes || _file.Length != _fileBytes || WindowsFiles.Identity(_file.SafeFileHandle) != _fileId)
            throw new IOException("The benchmark target's expected size or identity changed.");
        return Target;
    }

    internal static void RequireSelectedMount(string mount, string expectedRoot)
    {
        string actual;
        try { actual = VolumeDiscovery.ResolveMount(mount).Root; }
        catch (Exception ex) when (IsFileException(ex))
        {
            throw new StorageVolumeChangedException($"The selected volume is unavailable: {ex.Message}", ex);
        }
        if (!string.Equals(actual, expectedRoot, StringComparison.OrdinalIgnoreCase))
            throw new StorageVolumeChangedException("The drive letter no longer points to the selected volume.");
    }

    public string[] CleanUp(bool deferDeletion = false)
    {
        List<string> errors = [];
        try
        {
            _file?.Dispose();
            if (!deferDeletion && _fileId is { } identity)
                WindowsFiles.RemoveOwned(Target, identity, directory: false);
            else if (!deferDeletion && _fileCreated)
                errors.Add($"The file remains because its identity could not be verified: {Target}");
        }
        catch (Exception ex) when (IsFileException(ex))
        {
            errors.Add($"{Target}: {ex.Message}");
        }

        if (_directoryHandle is not null)
        {
            using SafeFileHandle directory = _directoryHandle;
            if (!deferDeletion)
            {
                try
                {
                    WindowsFiles.RequirePath(directory, SessionDirectory);
                    WindowsFiles.RequireRegular(directory, directory: true);
                    WindowsFiles.MarkForDeletion(directory);
                }
                catch (Exception ex) when (IsFileException(ex))
                {
                    errors.Add($"{SessionDirectory}: {ex.Message}");
                }
            }
        }

        if (_recovery is not null)
        {
            try { _recovery.Close(removeRecord: !deferDeletion && errors.Count == 0); }
            catch (Exception ex) when (IsFileException(ex)) { errors.Add($"Recovery record: {ex.Message}"); }
        }
        return errors.ToArray();
    }

    internal static bool IsFileException(Exception ex) =>
        ex is Win32Exception or IOException or UnauthorizedAccessException or System.Security.SecurityException;
}

internal sealed class StorageInsufficientSpaceException(string message) : IOException(message);
