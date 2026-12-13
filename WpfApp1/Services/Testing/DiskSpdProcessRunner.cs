using System;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32.SafeHandles;

namespace Overseer.Services.Testing;

internal sealed record ProcessResult(int? ExitCode, string StandardOutput, string StandardError, bool TimedOut, bool Cancelled,
    TimeSpan WallTime, ulong? PeakProcessCommitBytes);
internal sealed class DiskSpdTerminationException(string message, Exception inner) : IOException(message, inner);

internal sealed class DiskSpdProcessRunner
{
    private const string OfficialArchiveBinaryHash = "DD4E57E1E8CCAF5D6437938F8AAB7F17E9A1E6D8FBA8A093006B7CADF16FAEA2";
    private readonly string _expectedHash;
    private readonly bool _archiveDiagnostic;

    internal DiskSpdProcessRunner(string expectedHash, bool archiveDiagnostic = false)
    {
        if (expectedHash.Length != 64 || !Array.TrueForAll(expectedHash.ToCharArray(), char.IsAsciiHexDigit))
            throw new InvalidDataException("The verified DiskSpd helper is not configured in this build.");
        _expectedHash = expectedHash.ToUpperInvariant();
        _archiveDiagnostic = archiveDiagnostic;
        if ((_expectedHash == OfficialArchiveBinaryHash) != archiveDiagnostic)
            throw new InvalidDataException("This helper is not approved for this distribution or diagnostic.");
    }

    internal Task<ProcessResult> RunAsync(StorageTestFile target, DiskSpdPass pass, TimeSpan timeout,
        CancellationToken token, bool profileOnly = false) =>
        Task.Run(() => RunCoreAsync(target, pass, timeout, token, profileOnly), token);

    internal FileStream OpenVerifiedHelper()
    {
        string helper = Path.Combine(AppContext.BaseDirectory, "ThirdParty", "DiskSpd", "diskspd.exe");
        using SafeFileHandle directory = WindowsFiles.Open(Path.GetDirectoryName(helper)!, directory: true);
        WindowsFiles.RequireRegular(directory, directory: true);
        FileStream verified = File.Open(helper, FileMode.Open, FileAccess.Read, FileShare.Read);
        try
        {
            WindowsFiles.RequireRegular(verified.SafeFileHandle, directory: false);
            WindowsFiles.RequireLocalPath(verified.SafeFileHandle, helper);
            if (Convert.ToHexString(SHA256.HashData(verified)) != _expectedHash)
                throw new InvalidDataException("DiskSpd does not match the approved x64 binary.");
            return verified;
        }
        catch
        {
            verified.Dispose();
            throw;
        }
    }

    internal static string GetLaunchPath(FileStream verified)
    {
        // CreateProcessW rejects volume-GUID executable paths on some systems.
        string helper = WindowsFiles.FinalPath(verified.SafeFileHandle, volumeNameFormat: 0);
        if (helper.Length < 7 || !helper.StartsWith(@"\\?\", StringComparison.Ordinal) ||
            !char.IsAsciiLetter(helper[4]) || helper[5] != ':' || helper[6] != '\\')
            throw new IOException("DiskSpd must be installed on a local drive with a drive letter.");
        return helper;
    }

    private async Task<ProcessResult> RunCoreAsync(StorageTestFile file, DiskSpdPass pass, TimeSpan timeout,
        CancellationToken token, bool profileOnly)
    {
        if (_archiveDiagnostic && !profileOnly &&
            pass.Configuration != DiskSpdPass.Create(StorageWorkload.Sequential1MiBQ1T1, StorageDirection.Read, 0, 2, 16L * StorageBenchmarkProfile.MiB).Configuration)
            throw new InvalidOperationException("The official archive helper only executes the local read diagnostic.");
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 17134) || RuntimeInformation.ProcessArchitecture != Architecture.X64)
            throw new PlatformNotSupportedException("The pinned DiskSpd build requires x64 Windows 10 version 1803 or later.");

        using FileStream verified = OpenVerifiedHelper();
        string helper = GetLaunchPath(verified);

        using SafeFileHandle job = CreateJobObject(IntPtr.Zero, null);
        if (job.IsInvalid) throw WindowsFiles.Error("Create DiskSpd job");
        JobLimits limits = new() { Basic = new BasicLimits { Flags = 0x2000 } }; // KILL_ON_JOB_CLOSE.
        if (!SetInformationJobObject(job, 9, ref limits, (uint)Marshal.SizeOf<JobLimits>()))
            throw WindowsFiles.Error("Configure DiskSpd job");

        using AnonymousPipeServerStream input = new(PipeDirection.Out, HandleInheritability.Inheritable);
        using AnonymousPipeServerStream output = new(PipeDirection.In, HandleInheritability.Inheritable);
        using AnonymousPipeServerStream error = new(PipeDirection.In, HandleInheritability.Inheritable);
        token.ThrowIfCancellationRequested();
        string target = file.GetVerifiedTarget(pass.Configuration.FileBytes);
        Stopwatch wallTime = Stopwatch.StartNew();
        ProcessInformation started = StartContained(helper, target, pass.Flags(profileOnly), job, input, output, error);
        using SafeFileHandle processHandle = new(started.Process, ownsHandle: true);
        using SafeFileHandle thread = new(started.Thread, ownsHandle: true);
        using Process process = Process.GetProcessById(checked((int)started.ProcessId));
        Task exited = process.WaitForExitAsync();
        input.DisposeLocalCopyOfClientHandle();
        output.DisposeLocalCopyOfClientHandle();
        error.DisposeLocalCopyOfClientHandle();
        input.Dispose();

        Task<string> stdout = Task.Run(() => ReadOutputAsync(output));
        Task<string> stderr = Task.Run(() => ReadOutputAsync(error));
        Task finished = Task.WhenAll(exited, stdout, stderr);
        using CancellationTokenSource deadline = new(timeout);
        using CancellationTokenSource stop = CancellationTokenSource.CreateLinkedTokenSource(token, deadline.Token);
        try
        {
            stop.Token.ThrowIfCancellationRequested();
            if (ResumeThread(thread) == uint.MaxValue) throw WindowsFiles.Error("Resume DiskSpd");
            await finished.WaitAsync(stop.Token).ConfigureAwait(false);
            return new(process.ExitCode, await stdout, await stderr, false, false, wallTime.Elapsed, PeakProcessCommit(job));
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
            if (!TerminateJobObject(job, 1) && !exited.IsCompleted)
            {
                var terminationError = WindowsFiles.Error("Terminate DiskSpd job");
                throw new DiskSpdTerminationException(terminationError.Message, terminationError);
            }

            // Do not let a driver that will not complete an I/O hang cancellation or shutdown.
            try { await finished.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false); }
            catch (TimeoutException) { }
            catch (Exception ex) when (ex is IOException or InvalidDataException)
            {
                // Closed or invalid output must not hide whether the job actually stopped.
            }
            return new(exited.IsCompletedSuccessfully ? process.ExitCode : null, string.Empty,
                stderr.IsCompletedSuccessfully ? stderr.Result : string.Empty, !token.IsCancellationRequested, token.IsCancellationRequested,
                wallTime.Elapsed, PeakProcessCommit(job));
        }
    }

    private static ulong? PeakProcessCommit(SafeFileHandle job) =>
        QueryInformationJobObject(job, 9, out JobLimits limits, (uint)Marshal.SizeOf<JobLimits>(), IntPtr.Zero)
            ? (ulong)limits.PeakProcessMemory
            : null;

    private static async Task<string> ReadOutputAsync(Stream stream)
    {
        using StreamReader reader = new(stream, Encoding.UTF8, leaveOpen: true);
        const int limit = 2 * 1024 * 1024;
        StringBuilder text = new();
        char[] buffer = new char[8192];
        bool tooLarge = false;
        int count;
        while ((count = await reader.ReadAsync(buffer.AsMemory()).ConfigureAwait(false)) != 0)
        {
            if (count <= limit - text.Length) text.Append(buffer, 0, count);
            else tooLarge = true;
        }
        if (tooLarge) throw new InvalidDataException("DiskSpd output hit the 2 Mi-character capture limit.");
        return text.ToString();
    }

    private static ProcessInformation StartContained(string helper, string target, string[] flags, SafeFileHandle job,
        AnonymousPipeServerStream input, AnonymousPipeServerStream output, AnonymousPipeServerStream error)
    {
        // The flags are generated internally, and only the two verified absolute paths need quoting.
        if (helper.Contains('"') || target.Contains('"')) throw new IOException("Invalid DiskSpd path.");
        StringBuilder command = new($"\"{helper}\" {string.Join(' ', flags)} \"{target}\"");
        IntPtr stdin = input.ClientSafePipeHandle.DangerousGetHandle();
        IntPtr stdout = output.ClientSafePipeHandle.DangerousGetHandle();
        IntPtr stderr = error.ClientSafePipeHandle.DangerousGetHandle();
        nuint size = 0;
        _ = InitializeProcThreadAttributeList(IntPtr.Zero, 2, 0, ref size);
        if (size == 0) throw WindowsFiles.Error("Size process attributes");
        IntPtr attributes = Marshal.AllocHGlobal(checked((int)size));
        GCHandle handles = GCHandle.Alloc(new[] { stdin, stdout, stderr }, GCHandleType.Pinned);
        GCHandle jobs = GCHandle.Alloc(new[] { job.DangerousGetHandle() }, GCHandleType.Pinned);
        bool initialized = false;
        try
        {
            initialized = InitializeProcThreadAttributeList(attributes, 2, 0, ref size);
            if (!initialized ||
                !UpdateProcThreadAttribute(attributes, 0, 0x00020002, handles.AddrOfPinnedObject(), (nuint)(3 * IntPtr.Size), IntPtr.Zero, IntPtr.Zero) ||
                !UpdateProcThreadAttribute(attributes, 0, 0x0002000D, jobs.AddrOfPinnedObject(), (nuint)IntPtr.Size, IntPtr.Zero, IntPtr.Zero))
                throw WindowsFiles.Error("Set inherited handles and job membership");

            StartupInfoEx startup = new()
            {
                Info = new StartupInfo
                {
                    Size = (uint)Marshal.SizeOf<StartupInfoEx>(), Flags = 0x100, // STARTF_USESTDHANDLES.
                    Input = stdin, Output = stdout, Error = stderr
                },
                Attributes = attributes
            };
            const uint suspendedWithAttributesNoWindow = 0x08080004;
            if (!CreateProcess(helper, command, IntPtr.Zero, IntPtr.Zero, true, suspendedWithAttributesNoWindow,
                IntPtr.Zero, Environment.SystemDirectory, ref startup, out ProcessInformation started))
                throw WindowsFiles.Error("Start contained DiskSpd process");
            return started;
        }
        finally
        {
            if (initialized) DeleteProcThreadAttributeList(attributes);
            jobs.Free();
            handles.Free();
            Marshal.FreeHGlobal(attributes);
            GC.KeepAlive(job);
            GC.KeepAlive(input);
            GC.KeepAlive(output);
            GC.KeepAlive(error);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BasicLimits
    {
        public long ProcessTime, JobTime;
        public uint Flags;
        public nuint MinWorkingSet, MaxWorkingSet;
        public uint ProcessLimit;
        public nuint Affinity;
        public uint PriorityClass, SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JobLimits
    {
        public BasicLimits Basic;
        public ulong ReadOperations, WriteOperations, OtherOperations, ReadBytes, WriteBytes, OtherBytes;
        public nuint ProcessMemory, JobMemory, PeakProcessMemory, PeakJobMemory;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct StartupInfo
    {
        public uint Size;
        public IntPtr Reserved, Desktop, Title;
        public uint X, Y, XSize, YSize, XChars, YChars, Fill, Flags;
        public ushort ShowWindow, ReservedLength;
        public IntPtr ReservedBuffer, Input, Output, Error;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct StartupInfoEx { public StartupInfo Info; public IntPtr Attributes; }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessInformation { public IntPtr Process, Thread; public uint ProcessId, ThreadId; }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateJobObject(IntPtr attributes, string? name);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetInformationJobObject(SafeFileHandle job, int infoClass, ref JobLimits limits, uint size);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool QueryInformationJobObject(SafeFileHandle job, int infoClass, out JobLimits limits, uint size, IntPtr returned);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool TerminateJobObject(SafeFileHandle job, uint exitCode);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool InitializeProcThreadAttributeList(IntPtr list, int count, uint flags, ref nuint size);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool UpdateProcThreadAttribute(IntPtr list, uint flags, nuint type, IntPtr value, nuint size,
        IntPtr previousValue, IntPtr returnSize);
    [DllImport("kernel32.dll")]
    private static extern void DeleteProcThreadAttributeList(IntPtr list);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CreateProcess(string application, StringBuilder command, IntPtr processAttributes, IntPtr threadAttributes,
        bool inheritHandles, uint flags, IntPtr environment, string workingDirectory, ref StartupInfoEx startup, out ProcessInformation process);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint ResumeThread(SafeFileHandle thread);
}
