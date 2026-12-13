using System.ComponentModel;
using System.Text.Json;
using System.Xml;
using System.Xml.Linq;

namespace Overseer.StorageBenchmarkPoc;

internal static class Program
{
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    private static async Task<int> Main(string[] args)
    {
        using CancellationTokenSource cancellation = new();
        ConsoleCancelEventHandler onCancel = (_, e) => { e.Cancel = true; cancellation.Cancel(); };
        Console.CancelKeyPress += onCancel;
        try
        {
            return await DispatchAsync(args, cancellation.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { Console.Error.WriteLine("Cancelled."); return 130; }
        catch (Exception ex) when (ex is ArgumentException or IOException or InvalidDataException or Win32Exception or UnauthorizedAccessException
            or NotSupportedException or XmlException or FormatException or OverflowException)
        {
            Console.Error.WriteLine(ex.Message);
            return 1;
        }
        finally { Console.CancelKeyPress -= onCancel; }
    }

    private static async Task<int> DispatchAsync(string[] args, CancellationToken token)
    {
        if (args is ["profiles"])
        {
            foreach (Workload item in Workload.Profiles)
                Console.WriteLine($"{item.Pattern} Q{item.QueueDepth}T1 {item.Direction}: {string.Join(' ', item.Flags())} <Overseer-created file>");
            return 0;
        }
        if (args is ["self-test"])
        {
            FixtureChecks.Run();
            return 0;
        }
        if (args is ["engine-self-test"] or ["engine-self-test", _])
        {
            await EngineChecks.RunAsync(args.Length == 2 ? args[1] : null, token).ConfigureAwait(false);
            return 0;
        }
        if (args is ["process-self-test", var processVolume])
        {
            await EngineChecks.CheckProcessAsync(processVolume, token).ConfigureAwait(false);
            return 0;
        }
        if (args is ["volume", var volume])
        {
            Console.WriteLine(JsonSerializer.Serialize(VolumeDiscovery.Get(volume), Json));
            return 0;
        }
        if (args is ["probe" or "validate-profiles", var mount])
            return await RunOnVolumeAsync(mount, args[0] == "validate-profiles", token).ConfigureAwait(false);

        Console.Error.WriteLine("Usage: volume X: | probe X: | validate-profiles X: | profiles | self-test | engine-self-test [X:] | process-self-test X:");
        return 2;
    }

    private static async Task<int> RunOnVolumeAsync(string mount, bool profilesOnly, CancellationToken token)
    {
        VolumeReport volume = VolumeDiscovery.Get(mount);
        Console.WriteLine(JsonSerializer.Serialize(volume, Json));
        Workload workload = Workload.Diagnostic;
        BenchmarkFile session = new(volume);
        Console.Error.WriteLine(profilesOnly
            ? "Creating an empty disposable target for profile validation."
            : $"Preparing a 16 MiB disposable file on {volume.MountPoint}. Even this read test writes and flushes its setup file.");
        string[] cleanupErrors;
        int status;
        try
        {
            await session.PrepareAsync(workload, token, profilesOnly).ConfigureAwait(false);
            Console.Error.WriteLine($"Disposable target: {session.Target}");
            status = profilesOnly
                ? await ValidateProfilesAsync(session, token).ConfigureAwait(false)
                : await ProbeAsync(session, workload, token).ConfigureAwait(false);
        }
        finally
        {
            cleanupErrors = session.CleanUp();
            foreach (string issue in cleanupErrors) Console.Error.WriteLine($"Cleanup incomplete: {issue}");
        }
        return cleanupErrors.Length > 0 && status == 0 ? 1 : status;
    }

    private static async Task<int> ProbeAsync(BenchmarkFile session, Workload workload, CancellationToken token)
    {
        ProcessResult process = await DiskSpdRunner.RunAsync(session, workload, TimeSpan.FromSeconds(20), token).ConfigureAwait(false);
        PrintProcessStatus(process);
        if (ExitStatus(process) is int failure) return failure;

        WorkloadResult result = DiskSpdXml.Read(process.StandardOutput);
        if (result.DiskSpdVersion != "2.3.0" || !IsDiagnosticResult(result, session, workload))
            throw new InvalidDataException("DiskSpd XML does not match the requested read workload and verified target.");

        Console.WriteLine(JsonSerializer.Serialize(new { Flags = workload.Flags(), Result = result }, Json));
        return 0;
    }

    private static bool IsDiagnosticResult(WorkloadResult result, BenchmarkFile session, Workload workload) =>
        string.Equals(result.ProfileTarget, session.Target, StringComparison.OrdinalIgnoreCase) &&
        string.Equals(result.ResultTarget, session.Target, StringComparison.OrdinalIgnoreCase) &&
        result.FileBytes == Workload.FileBytes && result.Workers == 1 && result.QueueDepth == workload.QueueDepth &&
        result.BlockBytes == workload.BlockBytes && !result.Random && result.Unbuffered && result.WriteRatio == 0 &&
        result.WarmupSeconds == Workload.WarmupSeconds && result.RequestedSeconds == Workload.DurationSeconds &&
        result.CooldownSeconds == Workload.CooldownSeconds && result.Write.Bytes == 0 && result.Write.Operations == 0 &&
        result.Read.Operations > 0 && result.Read.Bytes == checked(result.Read.Operations * (uint)workload.BlockBytes);

    private static async Task<int> ValidateProfilesAsync(BenchmarkFile session, CancellationToken token)
    {
        foreach (Workload profile in Workload.Profiles)
        {
            ProcessResult process = await DiskSpdRunner.RunAsync(session, profile, TimeSpan.FromSeconds(10), token, profileOnly: true).ConfigureAwait(false);
            PrintProcessStatus(process);
            if (ExitStatus(process) is int failure) return failure;

            var xml = XElement.Parse(process.StandardOutput);
            var target = xml.Element("TimeSpans")?.Element("TimeSpan")?.Element("Targets")?.Element("Target");
            if (xml.Name != "Profile" || target is null ||
                !string.Equals((string?)target.Element("Path"), session.Target, StringComparison.OrdinalIgnoreCase) ||
                (int?)target.Element("BlockSize") != profile.BlockBytes || (int?)target.Element("RequestCount") != profile.QueueDepth ||
                (int?)target.Element("ThreadsPerFile") != 1 || (int?)target.Element("WriteRatio") != (profile.Direction == IoDirection.Read ? 0 : 100) ||
                (bool?)target.Element("DisableOSCache") != true ||
                (int?)target.Element(profile.Pattern == IoPattern.Random ? "Random" : "StrideSize") != profile.BlockBytes ||
                target.Element("FileSize") is not null)
            {
                throw new InvalidDataException("DiskSpd profile XML did not match the requested configuration.");
            }
            Console.WriteLine($"Profile accepted: {profile.Pattern} {profile.BlockBytes} bytes Q{profile.QueueDepth}T1 {profile.Direction}");
        }
        return 0;
    }

    private static void PrintProcessStatus(ProcessResult process) =>
        Console.WriteLine(JsonSerializer.Serialize(new
        {
            process.ExitCode, process.TimedOut, process.Cancelled,
            WallSeconds = process.WallTime.TotalSeconds, process.PeakProcessCommitBytes, process.StandardError
        }, Json));

    private static int? ExitStatus(ProcessResult process)
    {
        if (process.Cancelled) return 130;
        if (process.TimedOut) return 124;
        return process.ExitCode == 0 ? null : 1;
    }
}
