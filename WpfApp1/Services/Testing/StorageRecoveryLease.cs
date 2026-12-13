using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Threading;
using Microsoft.Win32.SafeHandles;

namespace Overseer.Services.Testing;

internal sealed class StorageRecoveryLease
{
    internal sealed record DirectoryEntry(Guid Session, string VolumeRoot, WindowsFiles.FileIdentity Identity);

    private const int MaxRecordBytes = 4096;
    private readonly FileStream _stream;
    private readonly string _path;
    private readonly WindowsFiles.FileIdentity _identity;

    private StorageRecoveryLease(FileStream stream, string path, WindowsFiles.FileIdentity identity)
    {
        _stream = stream;
        _path = path;
        _identity = identity;
    }

    private static string JournalFolder => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "TechPvnk", "Overseer", "StorageRecovery");

    public static StorageRecoveryLease Create(Guid id, string volumeRoot, WindowsFiles.FileIdentity identity)
    {
        Directory.CreateDirectory(JournalFolder);
        using SafeFileHandle parent = WindowsFiles.Open(JournalFolder, directory: true);
        WindowsFiles.RequireRegular(parent, directory: true);
        WindowsFiles.RequireLocalPath(parent, JournalFolder);
        string path = WindowsFiles.FinalPath(parent).TrimEnd('\\') + "\\" + id.ToString("N") + ".jsonl";
        FileStream stream = new(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
        try
        {
            WindowsFiles.RequirePath(stream.SafeFileHandle, path);
            WindowsFiles.RequireRegular(stream.SafeFileHandle, directory: false);
            var lease = new StorageRecoveryLease(stream, path, WindowsFiles.Identity(stream.SafeFileHandle));
            lease.Write(new DirectoryEntry(id, volumeRoot, identity));
            return lease;
        }
        catch
        {
            stream.Dispose();
            throw;
        }
    }

    public void RecordFile(WindowsFiles.FileIdentity identity) => Write(identity);

    private void Write<T>(T value)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(value) + "\n");
        _stream.Write(bytes);
        _stream.Flush(flushToDisk: true);
    }

    public void Close(bool removeRecord)
    {
        _stream.Dispose();
        if (removeRecord) WindowsFiles.RemoveOwned(_path, _identity, directory: false);
    }

    public static IReadOnlyList<string> Recover(VolumeReport volume, CancellationToken token)
    {
        List<string> errors = [];
        if (!Directory.Exists(JournalFolder)) return errors;
        using SafeFileHandle parent = WindowsFiles.Open(JournalFolder, directory: true);
        WindowsFiles.RequireRegular(parent, directory: true);
        WindowsFiles.RequireLocalPath(parent, JournalFolder);
        string journalRoot = WindowsFiles.FinalPath(parent).TrimEnd('\\');
        foreach (string candidate in Directory.EnumerateFiles(JournalFolder, "*.jsonl"))
        {
            token.ThrowIfCancellationRequested();
            if (!Guid.TryParseExact(Path.GetFileNameWithoutExtension(candidate), "N", out Guid id)) continue;
            string path = journalRoot + "\\" + id.ToString("N") + ".jsonl";
            WindowsFiles.FileIdentity? removed = null;
            try
            {
                using FileStream stream = new(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
                WindowsFiles.RequirePath(stream.SafeFileHandle, path);
                WindowsFiles.RequireRegular(stream.SafeFileHandle, directory: false);
                if (stream.Length > MaxRecordBytes) throw new InvalidDataException("Oversized recovery record.");
                using StreamReader reader = new(stream, Encoding.UTF8, leaveOpen: true);
                var entry = JsonSerializer.Deserialize<DirectoryEntry>(reader.ReadLine() ?? "");
                if (entry is null || entry.Session != id || !string.Equals(entry.VolumeRoot, volume.VolumeRoot, StringComparison.OrdinalIgnoreCase))
                    continue;

                string? fileRecord = reader.ReadLine();
                WindowsFiles.FileIdentity? fileId = fileRecord is null
                    ? null : JsonSerializer.Deserialize<WindowsFiles.FileIdentity>(fileRecord);
                if (reader.ReadLine() is not null) throw new InvalidDataException("Unexpected recovery data.");
                StorageTestFile.RequireSelectedMount(volume.MountPoint, volume.VolumeRoot);
                RecoverSession(volume.VolumeRoot, entry, fileId);
                removed = WindowsFiles.Identity(stream.SafeFileHandle);
            }
            catch (IOException ex) when ((ex.HResult & 0xFFFF) is 2 or 3 or 32 or 33)
            {
                // Another Overseer process can still own the journal or finish its own cleanup.
                continue;
            }
            catch (Exception ex) when (StorageTestFile.IsFileException(ex) || ex is JsonException or InvalidDataException)
            {
                errors.Add($"Recovery left {id:N} in place: {ex.Message}");
            }

            if (removed is { } identity)
            {
                try { WindowsFiles.RemoveOwned(path, identity, directory: false); }
                catch (Exception ex) when (StorageTestFile.IsFileException(ex))
                {
                    errors.Add($"Recovery record {id:N}: {ex.Message}");
                }
            }
        }
        return errors;
    }

    internal static void RecoverSession(string volumeRoot, DirectoryEntry entry, WindowsFiles.FileIdentity? fileId)
    {
        if (!VolumeDiscovery.IsVolumeRoot(volumeRoot) || !string.Equals(volumeRoot, entry.VolumeRoot, StringComparison.OrdinalIgnoreCase))
            throw new IOException("Recovery volume does not match the saved volume.");
        using SafeFileHandle root = WindowsFiles.Open(volumeRoot, directory: true);
        WindowsFiles.RequirePath(root, volumeRoot);
        WindowsFiles.RequireRegular(root, directory: true);
        if (WindowsFiles.Identity(root).VolumeSerial != entry.Identity.VolumeSerial)
            throw new IOException("Recovery volume serial changed.");

        string directory = StorageTestFile.DirectoryFor(volumeRoot, entry.Session);
        SafeFileHandle owner;
        try { owner = WindowsFiles.Open(directory, directory: true, forDelete: true); }
        catch (Win32Exception ex) when (ex.NativeErrorCode is 2 or 3) { return; }
        using (owner)
        {
            WindowsFiles.RequirePath(owner, directory);
            WindowsFiles.RequireRegular(owner, directory: true);
            WindowsFiles.RequirePrivateDirectory(owner);
            if (WindowsFiles.Identity(owner) != entry.Identity)
                throw new IOException("Recovery directory identity changed.");
            if (fileId is { } file)
            {
                if (file.VolumeSerial != entry.Identity.VolumeSerial)
                    throw new IOException("Recovery file volume does not match the directory.");
                try { WindowsFiles.RemoveOwned(directory + "\\benchmark.bin", file, directory: false); }
                catch (Win32Exception ex) when (ex.NativeErrorCode is 2 or 3) { }
            }
            // The kernel refuses this if the directory contains anything we cannot verify.
            WindowsFiles.MarkForDeletion(owner);
        }
    }
}
