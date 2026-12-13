using System.ComponentModel;
using System.Xml.Linq;

namespace Overseer.StorageBenchmarkPoc;

internal static class EngineChecks
{
    private const int MiB = StorageBenchmarkProfile.MiB;

    public static async Task RunAsync(string? mount, CancellationToken token)
    {
        FixtureChecks.Run();
        var quick = new StorageBenchmarkProfile(StorageProfileKind.Quick);
        var standard = new StorageBenchmarkProfile(StorageProfileKind.Standard);
        Require(quick.FileSizeMiB == 512 && quick.Passes == 1 && quick.MeasurementSeconds == 2);
        Require(standard.FileSizeMiB == 1024 && standard.Passes == 3 && standard.WarmupSeconds == 1);
        Require(new StorageBenchmarkProfile(StorageProfileKind.Standard, 4096, 5).FileBytes == 4L * 1024 * MiB);
        Refuse<ArgumentOutOfRangeException>(() => new StorageBenchmarkProfile(StorageProfileKind.Quick, 256));
        Refuse<ArgumentOutOfRangeException>(() => new StorageBenchmarkProfile(StorageProfileKind.Standard, passes: 2));

        var selection = new StorageVolumeSelection("X:", "fixture", "Fixture", "NTFS");
        var request = new StorageBenchmarkRequest(selection, standard);
        var plan = DiskSpdPass.Plan(request);
        Require(plan.Length == 8 && plan.All(p => p.Configuration.Workers == 1));
        Require(plan.Count(p => p.Configuration.Direction == StorageDirection.Write && p.Flags(false).Contains("-w100")) == 4);
        Require(DiskSpdPass.Plan(request with { Mode = StorageMode.Read }).Length == 4);
        Require(DiskSpdPass.Plan(request with { Mode = StorageMode.Write, Workload = StorageWorkload.Random4KiBQ32T1 }).Length == 1);
        Refuse<ArgumentOutOfRangeException>(() => DiskSpdPass.Plan(request with { Mode = (StorageMode)100 }));
        Refuse<InvalidDataException>(() => new DiskSpdProcessRunner(
            "DD4E57E1E8CCAF5D6437938F8AAB7F17E9A1E6D8FBA8A093006B7CADF16FAEA2"));

        CheckXml();
        await CheckMeasurementAsync(plan, token);
        await CheckCoordinatorAsync();
        if (mount is not null) await CheckWindowsFilesAsync(mount, token);
        Console.WriteLine("Storage engine checks passed.");
    }

    private static void CheckXml()
    {
        string fixture = Path.Combine(AppContext.BaseDirectory, "fixtures", "diskspd-2.3-seq-read.xml");
        var parsed = DiskSpdXml.Read(File.ReadAllText(fixture));
        var read = DiskSpdPass.Create(StorageWorkload.Sequential1MiBQ1T1, StorageDirection.Read, 0, 2, 16 * MiB).Configuration;
        var sample = StorageBenchmarkService.VerifyPass(parsed, read, parsed.ResultTarget, 1);
        Require(sample.MBps == 520.617984 && sample.Iops == 496.5);
        Refuse<InvalidDataException>(() => StorageBenchmarkService.VerifyPass(parsed, read, @"D:\different", 1));
        Refuse<InvalidDataException>(() => StorageBenchmarkService.VerifyPass(parsed with { MeasuredSeconds = 1 }, read, parsed.ResultTarget, 1));
        Refuse<InvalidDataException>(() => StorageBenchmarkService.VerifyPass(parsed with { WriteThrough = true }, read, parsed.ResultTarget, 1));
        Refuse<InvalidDataException>(() => StorageBenchmarkService.VerifyPass(parsed with { DiskSpdVersion = "2.2.0" }, read, parsed.ResultTarget, 1));
        Refuse<InvalidDataException>(() => StorageBenchmarkService.VerifyPass(parsed with { QueueDepth = 4 }, read, parsed.ResultTarget, 1));
        Refuse<InvalidDataException>(() => StorageBenchmarkService.VerifyPass(parsed with { Workers = 2 }, read, parsed.ResultTarget, 1));

        XElement xml = XElement.Load(fixture);
        xml.Descendants("WriteRatio").Single().Value = "100";
        XElement target = xml.Elements("TimeSpan").Single().Element("Thread")!.Element("Target")!;
        target.Element("WriteBytes")!.Value = target.Element("ReadBytes")!.Value;
        target.Element("WriteCount")!.Value = target.Element("ReadCount")!.Value;
        target.Element("ReadBytes")!.Value = "0";
        target.Element("ReadCount")!.Value = "0";
        xml.Descendants("Latency").Single().ReplaceWith(new XElement("Latency", new XElement("AverageWriteMilliseconds", "3.012")));
        var write = DiskSpdXml.Read(xml.ToString());
        var written = StorageBenchmarkService.VerifyPass(write, read with { Direction = StorageDirection.Write }, write.ResultTarget, 1);
        Require(written.MBps == sample.MBps && written.AverageLatencyMs == 3.012 && written.Iops == sample.Iops);
        Refuse<InvalidDataException>(() => StorageBenchmarkService.VerifyPass(write, read, write.ResultTarget, 1));
    }

    public static async Task CheckProcessAsync(string mount, CancellationToken token)
    {
        VolumeReport volume = VolumeDiscovery.Get(mount);
        BenchmarkFile file = new(volume);
        try
        {
            await file.PrepareAsync(Workload.Diagnostic, token);
            TimeSpan timeout = TimeSpan.FromMilliseconds(450);
            ProcessResult expired = await DiskSpdRunner.RunAsync(file, Workload.Diagnostic, timeout, token);
            Require(expired.TimedOut && !expired.Cancelled && expired.ExitCode is not (null or 0));

            using CancellationTokenSource stop = CancellationTokenSource.CreateLinkedTokenSource(token);
            stop.CancelAfter(TimeSpan.FromMilliseconds(900));
            ProcessResult cancelled = await DiskSpdRunner.RunAsync(file, Workload.Diagnostic, TimeSpan.FromSeconds(10), stop.Token);
            Require(cancelled.Cancelled && !cancelled.TimedOut && cancelled.ExitCode is not (null or 0));
        }
        finally { Require(file.CleanUp().Length == 0); }
        Require(!Directory.Exists(file.SessionDirectory));
        Console.WriteLine("Native DiskSpd timeout and cancellation confirmed child exit and target cleanup.");
    }

    private static async Task CheckMeasurementAsync(DiskSpdPass[] plan, CancellationToken outerToken)
    {
        var stats = StorageBenchmarkResult.Summarize(plan[0].Configuration, 5,
            [Sample(1, 9, null), Sample(2, 1, 2), Sample(3, 5, 4)]);
        Require(stats.ValidPasses == 3 && stats.MedianMBps == 5 && stats.MedianLatencyMs == 3);
        Require(StorageBenchmarkResult.Summarize(plan[0].Configuration, 1, []).MedianMBps is null);

        var crash = new ProcessResult(7, "", "native failure", false, false, TimeSpan.Zero, null);
        var failure = StorageBenchmarkService.ProcessFailure(crash)!;
        Require(failure.Kind == StorageFailureKind.ProcessExit && failure.ExitCode == 7);
        Require(StorageBenchmarkService.ProcessFailure(crash with { TimedOut = true })?.Kind == StorageFailureKind.Timeout);
        Require(StorageBenchmarkService.ProcessFailure(crash with { Cancelled = true }) is null);
        Require(StorageBenchmarkService.ProcessFailure(crash with { Cancelled = true, ExitCode = null })?.Kind == StorageFailureKind.ProcessTermination);
        foreach (var (code, kind) in new[] { (21, StorageFailureKind.VolumeUnavailable), (112, StorageFailureKind.InsufficientSpace),
            (5, StorageFailureKind.AccessDenied), (32, StorageFailureKind.FileInUse), (1117, StorageFailureKind.DeviceIo) })
        {
            var classified = StorageBenchmarkService.ClassifyFailure(StorageBenchmarkPhase.Measurement,
                StorageFailureKind.Unexpected, new Win32Exception(code));
            Require(classified.Kind == kind && classified.WindowsError == code);
        }

        List<StorageBenchmarkResult> results = [];
        List<StorageBenchmarkFailure> failures = [];
        int started = 0;
        await StorageBenchmarkService.MeasureAsync(plan, 3, results, failures, (_, _) => started++,
            (_, pass) => Task.FromResult(pass == 2 ? new StoragePassResult(pass, null, null, null, null, null, null, failure)
                : Sample(pass, 10, null)), () => { }, outerToken);
        Require(started == 2 && results.Count == plan.Length && failures.Count == 1 &&
            results[0].ValidPasses == 1 && results[1].ValidPasses == 0);
        Require(failures[0].Workload == plan[0].Configuration && failures[0].Pass == 2);

        using CancellationTokenSource stop = CancellationTokenSource.CreateLinkedTokenSource(outerToken);
        started = 0;
        results.Clear();
        failures.Clear();
        try
        {
            await StorageBenchmarkService.MeasureAsync(plan, 3, results, failures, (_, pass) =>
            {
                if (pass == 2) stop.Cancel();
            }, (_, pass) =>
            {
                started++;
                return Task.FromResult(Sample(pass, 10, null));
            }, () => { }, stop.Token);
            throw new InvalidOperationException("Cancellation did not stop scheduled passes.");
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        Require(started == 1 && results[0].ValidPasses == 1);
    }

    private static async Task CheckCoordinatorAsync()
    {
        using TestCoordinator coordinator = new();
        Task<bool> pending = coordinator.StartAsync(TestLabOperation.StorageBenchmark, async cancellation =>
        {
            await Task.Delay(Timeout.Infinite, cancellation);
            return true;
        });
        Require(coordinator.ActiveKind == TestLabOperation.StorageBenchmark);
        Refuse<InvalidOperationException>(() => coordinator.StartBenchmarkAsync(1, null));
        Refuse<InvalidOperationException>(() => coordinator.StartStressAsync(1, null));
        await coordinator.StopAsync().WaitAsync(TimeSpan.FromSeconds(5));
        Require(!coordinator.IsRunning && pending.IsCanceled);

        Task<CpuStressResult> stress = coordinator.StartStressAsync(1, null);
        Refuse<InvalidOperationException>(() => coordinator.StartAsync(TestLabOperation.StorageBenchmark, _ => Task.FromResult(true)));
        await coordinator.StopAsync().WaitAsync(TimeSpan.FromSeconds(5));
        Require(!coordinator.IsRunning && (await stress).StopReason == CpuTestStopReason.UserStopped);

        using TestCoordinator ending = new();
        TaskCompletionSource cleanup = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource stopRequested = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<bool> active = ending.StartAsync(TestLabOperation.StorageBenchmark, async token =>
        {
            using var registration = token.Register(() => stopRequested.TrySetResult());
            await cleanup.Task;
            return token.IsCancellationRequested;
        });
        try
        {
            await Task.Run(() => ending.Dispose(waitForCompletion: false)).WaitAsync(TimeSpan.FromSeconds(5));
            await stopRequested.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Require(!active.IsCompleted && ending.IsRunning);
        }
        finally { cleanup.TrySetResult(); }
        Require(await active.WaitAsync(TimeSpan.FromSeconds(5)) && !ending.IsRunning);
    }

    private static async Task CheckWindowsFilesAsync(string mount, CancellationToken token)
    {
        VolumeReport volume = VolumeDiscovery.Get(mount);
        StorageVolumeSelection selection = await StorageBenchmarkService.InspectVolumeAsync(mount, token);
        var request = new StorageBenchmarkRequest(selection with { VolumeId = "wrong" }, new(StorageProfileKind.Quick), StorageMode.Read);
        using TestCoordinator coordinator = new();
        var service = new StorageBenchmarkService(new SmartctlService());
        var rejected = await coordinator.StartStorageBenchmarkAsync(service, request, null);
        Require(rejected.State == StorageBenchmarkState.Error && rejected.Failures.Single().Kind == StorageFailureKind.VolumeUnavailable);
        var noHelper = await coordinator.StartStorageBenchmarkAsync(service, request with { Volume = selection }, null);
        Require(noHelper.State == StorageBenchmarkState.Error && noHelper.Failures.Single().Kind == StorageFailureKind.HelperUnavailable);

        StorageTestFile file = new(volume, MiB);
        string path = file.SessionDirectory;
        try
        {
            await file.PrepareAsync([4096], token, createRecoveryRecord: true);
            Require(File.Exists(file.GetVerifiedTarget(MiB)));
            Refuse<IOException>(() => file.GetVerifiedTarget(0));
        }
        finally { Require(file.CleanUp().Length == 0); }
        Require(!Directory.Exists(path));

        StorageTestFile deferred = new(volume, MiB);
        try
        {
            await deferred.PrepareAsync([4096], token, createRecoveryRecord: true);
            Require(deferred.CleanUp(deferDeletion: true).Length == 0);
            Require(File.Exists(deferred.Target));
            StorageRecoveryLease.Recover(volume, token);
            Require(!Directory.Exists(deferred.SessionDirectory));
        }
        finally
        {
            StorageRecoveryLease.Recover(volume, CancellationToken.None);
        }

        Guid session = Guid.NewGuid();
        string directory = StorageTestFile.DirectoryFor(volume.VolumeRoot, session);
        string target = directory + "\\benchmark.bin";
        WindowsFiles.FileIdentity dirId;
        WindowsFiles.FileIdentity fileId;
        using (var dir = WindowsFiles.CreatePrivateDirectory(directory))
        using (var handle = WindowsFiles.CreateDataFile(target))
        {
            dirId = WindowsFiles.Identity(dir);
            fileId = WindowsFiles.Identity(handle);
        }
        var entry = new StorageRecoveryLease.DirectoryEntry(session, volume.VolumeRoot, dirId);
        StorageRecoveryLease? journal = null;
        try
        {
            Refuse<IOException>(() => StorageRecoveryLease.RecoverSession(volume.VolumeRoot, entry, fileId with { IdLow = ~fileId.IdLow }));
            Refuse<IOException>(() => StorageRecoveryLease.RecoverSession(volume.VolumeRoot, entry with { Identity = dirId with { IdLow = ~dirId.IdLow } }, fileId));
            Require(File.Exists(target));
            journal = StorageRecoveryLease.Create(session, volume.VolumeRoot, dirId);
            journal.RecordFile(fileId);
            StorageRecoveryLease.Recover(volume, token);
            Require(File.Exists(target));
            journal.Close(removeRecord: false);
            journal = null;
            var errors = StorageRecoveryLease.Recover(volume, token);
            if (Directory.Exists(directory))
                throw new InvalidOperationException("Journal recovery did not clean up its owned directory: " + string.Join("; ", errors));
        }
        finally
        {
            journal?.Close(removeRecord: false);
            StorageRecoveryLease.RecoverSession(volume.VolumeRoot, entry, fileId);
        }
        Require(!Directory.Exists(directory));
        Guid protectedSession = Guid.NewGuid();
        string protectedDirectory = StorageTestFile.DirectoryFor(volume.VolumeRoot, protectedSession);
        string marker = protectedDirectory + "\\unrelated.fixture";
        WindowsFiles.FileIdentity protectedDirectoryId;
        WindowsFiles.FileIdentity markerId;
        using (var dir = WindowsFiles.CreatePrivateDirectory(protectedDirectory))
        using (var ownedMarker = WindowsFiles.CreateDataFile(marker))
        {
            protectedDirectoryId = WindowsFiles.Identity(dir);
            markerId = WindowsFiles.Identity(ownedMarker);
        }
        var protectedEntry = new StorageRecoveryLease.DirectoryEntry(protectedSession, volume.VolumeRoot, protectedDirectoryId);
        try
        {
            Refuse<Win32Exception>(() => StorageRecoveryLease.RecoverSession(volume.VolumeRoot, protectedEntry, null));
            Require(File.Exists(marker));
        }
        finally
        {
            WindowsFiles.RemoveOwned(marker, markerId, directory: false);
            StorageRecoveryLease.RecoverSession(volume.VolumeRoot, protectedEntry, null);
        }
        Console.WriteLine($"Verified file cleanup, interrupted-session recovery, and volume mismatch refusal on {volume.MountPoint}");
    }

    private static StoragePassResult Sample(int pass, double speed, double? latency) =>
        new(pass, 2, 4096, 1, speed, speed, latency, null);

    private static void Refuse<T>(Action action) where T : Exception
    {
        try { action(); }
        catch (T) { return; }
        throw new InvalidOperationException($"Missing expected {typeof(T).Name}.");
    }

    private static void Require(bool condition)
    {
        if (!condition) throw new InvalidOperationException("Storage engine check failed.");
    }
}
