using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Xml;

namespace Overseer.Services.Testing;

public sealed class StorageBenchmarkService
{
    public const string BenchmarkVersion = "Overseer Storage Benchmark 1.0";
    internal const string PinnedVersion = "2.3.0";
    private readonly SmartctlService _smartctl;
    private readonly StorageTelemetryProvider _telemetry;

    public StorageBenchmarkService(SmartctlService smartctl)
    {
        _smartctl = smartctl;
        _telemetry = new(smartctl);
    }

    internal Task<(StorageVolumeOption[] Volumes, bool HelperReady)> DiscoverAsync() => Task.Run(() =>
    {
        var options = DriveInfo.GetDrives().Select(drive =>
        {
            string mount = drive.Name;
            StorageVolumeOption Unavailable(StorageVolumeBlock reason) =>
                new(mount, null, null, null, null, null, null, reason, null);
            try
            {
                if (drive.DriveType is not (DriveType.Fixed or DriveType.Removable))
                    return Unavailable(StorageVolumeBlock.NotLocal);
                VolumeReport volume = VolumeDiscovery.Get(mount);
                var block = volume.ReadOnly ? StorageVolumeBlock.ReadOnly
                    : !volume.SupportsAcls || volume.FileSystem is not ("NTFS" or "ReFS") ? StorageVolumeBlock.FileSystem
                    : volume.LogicalSectorBytes == 0 || 4096 % volume.LogicalSectorBytes != 0 ? StorageVolumeBlock.SectorSize
                    : StorageVolumeBlock.None;
                var disk = volume.Disks.Count == 1 ? volume.Disks[0] : null;
                var serial = StorageTelemetryProvider.DirectSerial(volume);
                return new StorageVolumeOption(mount, new(mount, volume.VolumeRoot, volume.Label, volume.FileSystem),
                    disk?.Model, disk?.Bus, disk?.IncursSeekPenalty, VolumeDiscovery.TotalBytes(volume.VolumeRoot), volume.AvailableBytes,
                    block, serial is null ? null : StorageTelemetryProvider.ToHealth(
                        StorageTelemetryProvider.FindMatch(_smartctl.CachedReports, serial)));
            }
            catch (Exception ex) when (StorageTestFile.IsFileException(ex))
            {
                return Unavailable(StorageVolumeBlock.Unavailable);
            }
        }).ToArray();

        try
        {
            VerifyHelper(new DiskSpdProcessRunner(ExpectedHash()));
            return (options, true);
        }
        catch (Exception ex) when (StorageTestFile.IsFileException(ex) || ex is InvalidDataException or PlatformNotSupportedException)
        {
            return (options, false);
        }
    });

    public static Task<StorageVolumeSelection> InspectVolumeAsync(string mount, CancellationToken token = default) =>
        Task.Run(() =>
        {
            var volume = VolumeDiscovery.Get(mount);
            return new StorageVolumeSelection(volume.MountPoint, volume.VolumeRoot, volume.Label, volume.FileSystem);
        }, token);

    internal Task<StorageBenchmarkRunResult> RunAsync(StorageBenchmarkRequest request,
        IProgress<StorageBenchmarkProgress>? progress, CancellationToken token) =>
        Task.Run(() => RunCoreAsync(request, progress, token));

    private async Task<StorageBenchmarkRunResult> RunCoreAsync(StorageBenchmarkRequest request,
        IProgress<StorageBenchmarkProgress>? progress, CancellationToken token)
    {
        DateTimeOffset startedAt = DateTimeOffset.UtcNow;
        Stopwatch clock = Stopwatch.StartNew();
        var state = StorageBenchmarkState.Preparing;
        var phase = StorageBenchmarkPhase.Validation;
        var failureKind = StorageFailureKind.InvalidRequest;
        List<StorageBenchmarkFailure> failures = [];
        List<StorageBenchmarkResult> results = [];
        StorageTestFile? testFile = null;
        StorageDriveHealth? firstHealth = null;
        StorageDriveHealth? lastHealth = null;
        StorageDriveHealth? latestHealth = null;
        int? peakTemperature = null;
        string? telemetryDetail = null;
        string? toolVersion = null;
        int stages = 0;
        int done = 0;
        int passCount = request?.Profile?.Passes ?? 0;
        StorageWorkloadConfiguration? current = null;
        int currentPass = 0;
        TimeSpan? passStartedAt = null;

        void Report() => progress?.Report(new(state, phase, current, currentPass, passCount, done, stages, clock.Elapsed)
        {
            PassStartedAt = passStartedAt, StartingHealth = firstHealth, LatestHealth = latestHealth,
            PeakTemperatureC = peakTemperature
        });

        void RecordHealth(StorageDriveHealth? sample)
        {
            if (sample is null) return;
            latestHealth = sample;
            if (sample.TemperatureC is int temperature && (peakTemperature is null || temperature > peakTemperature))
                peakTemperature = temperature;
        }

        try
        {
            Report();
            token.ThrowIfCancellationRequested();
            DiskSpdPass[] plan = DiskSpdPass.Plan(request!);
            stages = plan.Length * passCount;

            failureKind = StorageFailureKind.VolumeUnavailable;
            VolumeReport volume = VolumeDiscovery.Get(request!.Volume.MountPoint);
            if (!string.Equals(volume.VolumeRoot, request.Volume.VolumeId, StringComparison.OrdinalIgnoreCase))
                throw new StorageVolumeChangedException("The selected drive is no longer the same volume.");

            failureKind = StorageFailureKind.HelperUnavailable;
            var runner = new DiskSpdProcessRunner(ExpectedHash());
            toolVersion = VerifyHelper(runner);

            phase = StorageBenchmarkPhase.Recovery;
            failureKind = StorageFailureKind.Recovery;
            Report();
            foreach (string error in StorageRecoveryLease.Recover(volume, token))
                failures.Add(new(phase, failureKind, error));

            phase = StorageBenchmarkPhase.StartTelemetry;
            failureKind = StorageFailureKind.Unexpected;
            Report();
            string? serial = StorageTelemetryProvider.DirectSerial(volume);
            if (serial is null)
            {
                telemetryDetail = "No uniquely attributable direct-attached disk. Drive telemetry was omitted.";
            }
            else
            {
                firstHealth = await _telemetry.ReadAsync(volume, token).ConfigureAwait(false);
                RecordHealth(firstHealth);
                if (firstHealth is null) telemetryDetail = "SMART did not return a unique match for the physical disk serial.";
            }
            SmartctlDevice? telemetryDevice = firstHealth is not null && serial is not null
                ? StorageTelemetryProvider.FindMatch(_smartctl.CachedReports, serial)?.Device : null;

            phase = StorageBenchmarkPhase.Preparation;
            failureKind = StorageFailureKind.FilePreparation;
            Report();
            testFile = new StorageTestFile(volume, request.Profile.FileBytes);
            await testFile.PrepareAsync(plan.Select(pass => pass.Configuration.BlockBytes).Distinct(), token,
                createRecoveryRecord: true).ConfigureAwait(false);

            state = StorageBenchmarkState.Running;
            phase = StorageBenchmarkPhase.Measurement;
            failureKind = StorageFailureKind.Unexpected;
            TimeSpan lastProbe = clock.Elapsed;
            await MeasureAsync(plan, passCount, results, failures, (pass, index) =>
            {
                current = pass.Configuration;
                currentPass = index;
                passStartedAt = null;
                Report();
            }, async (pass, index) =>
            {
                // Sample between passes so SMART calls are outside DiskSpd's measured interval.
                if (telemetryDevice is not null && serial is not null && clock.Elapsed - lastProbe >= TimeSpan.FromSeconds(12))
                {
                    lastProbe = clock.Elapsed;
                    using var budget = CancellationTokenSource.CreateLinkedTokenSource(token);
                    budget.CancelAfter(TimeSpan.FromSeconds(2));
                    try
                    {
                        var report = await _smartctl.ReadDeviceAsync(telemetryDevice, budget.Token).ConfigureAwait(false);
                        if (report is { IsAvailable: true } &&
                            string.Equals(report.SerialNumber?.Trim(), serial, StringComparison.OrdinalIgnoreCase))
                            RecordHealth(StorageTelemetryProvider.ToHealth(report));
                    }
                    catch (OperationCanceledException) when (!token.IsCancellationRequested) { }
                    catch (Exception ex) when (StorageTestFile.IsFileException(ex)) { }
                }
                passStartedAt = clock.Elapsed;
                Report();
                TimeSpan timeout = TimeSpan.FromSeconds(pass.Configuration.WarmupSeconds + pass.Configuration.MeasurementSeconds + 20);
                ProcessResult process = await runner.RunAsync(testFile, pass, timeout, token).ConfigureAwait(false);
                var failure = ProcessFailure(process);
                if (process.Cancelled && failure is null) throw new OperationCanceledException(token);
                if (failure?.Kind != StorageFailureKind.ProcessTermination)
                {
                    testFile.GetVerifiedTarget(pass.Configuration.FileBytes);
                }
                if (failure is not null) return FailedPass(index, failure);
                token.ThrowIfCancellationRequested();

                try
                {
                    return VerifyPass(DiskSpdXml.Read(process.StandardOutput), pass.Configuration, testFile.Target, index)
                        with { PeakHelperCommitBytes = process.PeakProcessCommitBytes };
                }
                catch (Exception ex) when (ex is InvalidDataException or XmlException or FormatException or OverflowException)
                {
                    return FailedPass(index, new(phase, StorageFailureKind.InvalidResult, ex.Message, process.ExitCode));
                }
            }, () => { done++; passStartedAt = null; Report(); }, token).ConfigureAwait(false);

            token.ThrowIfCancellationRequested();
            phase = StorageBenchmarkPhase.EndTelemetry;
            failureKind = StorageFailureKind.VolumeUnavailable;
            current = null;
            currentPass = 0;
            Report();
            StorageTestFile.RequireSelectedMount(volume.MountPoint, volume.VolumeRoot);
            if (serial is not null)
            {
                try
                {
                    VolumeReport latest = VolumeDiscovery.Get(volume.MountPoint);
                    if (string.Equals(latest.VolumeRoot, volume.VolumeRoot, StringComparison.OrdinalIgnoreCase) &&
                        string.Equals(StorageTelemetryProvider.DirectSerial(latest), serial, StringComparison.OrdinalIgnoreCase) &&
                        latest.Disks[0].DiskNumber == volume.Disks[0].DiskNumber)
                    {
                        lastHealth = await _telemetry.ReadAsync(latest, token).ConfigureAwait(false);
                        RecordHealth(lastHealth);
                    }
                    else
                        throw new StorageVolumeChangedException("The volume or physical disk changed before the ending SMART sample.");
                }
                catch (Exception ex) when (StorageTestFile.IsFileException(ex) && ex is not StorageVolumeChangedException)
                {
                    telemetryDetail = $"Ending SMART sample unavailable: {ex.Message}";
                }
            }
            token.ThrowIfCancellationRequested();
            state = failures.Any(failure => failure.Phase != StorageBenchmarkPhase.Recovery)
                ? StorageBenchmarkState.Error : StorageBenchmarkState.Completed;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            state = failures.Any(failure => failure.Phase != StorageBenchmarkPhase.Recovery)
                ? StorageBenchmarkState.Error : StorageBenchmarkState.Cancelled;
        }
        catch (Exception ex)
        {
            state = StorageBenchmarkState.Error;
            failures.Add(ClassifyFailure(phase, failureKind, ex));
        }
        finally
        {
            var outcome = state;
            state = StorageBenchmarkState.Stopping;
            phase = StorageBenchmarkPhase.Cleanup;
            Report();
            if (testFile is not null)
            {
                bool deferDeletion = failures.Any(failure => failure.Kind == StorageFailureKind.ProcessTermination);
                foreach (string error in testFile.CleanUp(deferDeletion))
                    failures.Add(new(phase, StorageFailureKind.Cleanup, error));
            }
            state = failures.Any(failure => failure.Phase == StorageBenchmarkPhase.Cleanup)
                ? StorageBenchmarkState.Error
                : outcome == StorageBenchmarkState.Completed && token.IsCancellationRequested ? StorageBenchmarkState.Cancelled : outcome;
            Report();
        }

        return new(BenchmarkVersion, toolVersion, state, request!, clock.Elapsed, token.IsCancellationRequested,
            results.AsReadOnly(), failures.AsReadOnly(), StorageTelemetryProvider.Summarize(firstHealth, lastHealth, telemetryDetail, peakTemperature))
        {
            StartedAt = startedAt
        };
    }

    private static string VerifyHelper(DiskSpdProcessRunner runner)
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 17134) || RuntimeInformation.ProcessArchitecture != Architecture.X64)
            throw new PlatformNotSupportedException("The pinned DiskSpd build requires x64 Windows 10 version 1803 or later.");
        using FileStream helper = runner.OpenVerifiedHelper();
        var version = FileVersionInfo.GetVersionInfo(DiskSpdProcessRunner.GetLaunchPath(helper));
        string identified = $"{version.FileMajorPart}.{version.FileMinorPart}.{version.FileBuildPart}";
        if (identified != PinnedVersion) throw new InvalidDataException("The approved helper must identify as DiskSpd 2.3.0.");
        return identified;
    }

    private static string ExpectedHash() =>
        typeof(StorageBenchmarkService).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
            .FirstOrDefault(attribute => attribute.Key == "OverseerDiskSpdSha256")?.Value ?? "";

    internal static async Task MeasureAsync(IReadOnlyList<DiskSpdPass> plan, int passCount,
        List<StorageBenchmarkResult> results, List<StorageBenchmarkFailure> failures,
        Action<DiskSpdPass, int> startingPass, Func<DiskSpdPass, int, Task<StoragePassResult>> runPass,
        Action finishedPass, CancellationToken token)
    {
        bool failed = false;
        foreach (DiskSpdPass pass in plan)
        {
            List<StoragePassResult> samples = [];
            try
            {
                if (failed) continue;
                for (int index = 1; index <= passCount; index++)
                {
                    token.ThrowIfCancellationRequested();
                    startingPass(pass, index);
                    token.ThrowIfCancellationRequested();
                    StoragePassResult sample;
                    try { sample = await runPass(pass, index).ConfigureAwait(false); }
                    catch (Exception ex) when (StorageTestFile.IsFileException(ex) || ex is InvalidDataException)
                    {
                        sample = FailedPass(index, ClassifyFailure(StorageBenchmarkPhase.Measurement, StorageFailureKind.Unexpected, ex));
                    }
                    if (sample.Failure is { } error)
                    {
                        error = error with { Workload = pass.Configuration, Pass = index };
                        samples.Add(sample with { Failure = error });
                        failures.Add(error);
                        failed = true;
                        break;
                    }
                    samples.Add(sample);
                    finishedPass();
                }
            }
            finally { results.Add(StorageBenchmarkResult.Summarize(pass.Configuration, passCount, samples)); }
        }
    }

    internal static StorageBenchmarkFailure? ProcessFailure(ProcessResult process)
    {
        const StorageBenchmarkPhase phase = StorageBenchmarkPhase.Measurement;
        if (process.ExitCode is null)
            return new(phase, StorageFailureKind.ProcessTermination, "DiskSpd termination could not be confirmed.");
        if (process.Cancelled) return null;
        if (process.TimedOut) return new(phase, StorageFailureKind.Timeout, "DiskSpd exceeded the pass deadline.", process.ExitCode);
        if (process.ExitCode != 0)
        {
            string detail = string.IsNullOrWhiteSpace(process.StandardError) ? "DiskSpd returned a nonzero exit code." : process.StandardError.Trim();
            return new(phase, StorageFailureKind.ProcessExit, detail[..Math.Min(2048, detail.Length)], process.ExitCode);
        }
        return null;
    }

    internal static StorageBenchmarkFailure ClassifyFailure(StorageBenchmarkPhase phase, StorageFailureKind fallback, Exception error)
    {
        static int? NativeCode(Exception ex) => ex is Win32Exception native ? native.NativeErrorCode
            : ((uint)ex.HResult & 0xffff0000) == 0x80070000 ? ex.HResult & 0xffff
            : ex.InnerException is { } inner ? NativeCode(inner) : null;

        int? code = NativeCode(error);
        var kind = error switch
        {
            DiskSpdTerminationException => StorageFailureKind.ProcessTermination,
            StorageVolumeChangedException => StorageFailureKind.VolumeUnavailable,
            StorageInsufficientSpaceException => StorageFailureKind.InsufficientSpace,
            _ when phase is StorageBenchmarkPhase.Preparation or StorageBenchmarkPhase.Measurement => code switch
            {
                21 or 55 or 1110 or 1112 or 1167 => StorageFailureKind.VolumeUnavailable,
                39 or 112 => StorageFailureKind.InsufficientSpace,
                5 => StorageFailureKind.AccessDenied,
                32 or 33 => StorageFailureKind.FileInUse,
                23 or 1117 => StorageFailureKind.DeviceIo,
                _ => fallback
            },
            _ => fallback
        };
        return new(phase, kind, error.Message) { WindowsError = code };
    }

    private static StoragePassResult FailedPass(int index, StorageBenchmarkFailure failure) =>
        new(index, null, null, null, null, null, null, failure);

    internal static StoragePassResult VerifyPass(WorkloadResult parsed, StorageWorkloadConfiguration requested, string target, int index)
    {
        bool read = requested.Direction == StorageDirection.Read;
        DirectionResult observed = read ? parsed.Read : parsed.Write;
        DirectionResult other = read ? parsed.Write : parsed.Read;
        if (!string.Equals(parsed.ProfileTarget, target, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(parsed.ResultTarget, target, StringComparison.OrdinalIgnoreCase) ||
            parsed.DiskSpdVersion != PinnedVersion || parsed.FileBytes != (ulong)requested.FileBytes ||
            parsed.Workers != requested.Workers || parsed.QueueDepth != requested.QueueDepth ||
            parsed.BlockBytes != requested.BlockBytes || parsed.Random != requested.Random || !parsed.Unbuffered ||
            parsed.WriteThrough != requested.WriteThrough || parsed.Alignment != requested.BlockBytes ||
            parsed.WriteRatio != (read ? 0 : 100) || parsed.WarmupSeconds != requested.WarmupSeconds ||
            parsed.RequestedSeconds != requested.MeasurementSeconds || parsed.CooldownSeconds != requested.CooldownSeconds ||
            parsed.MeasuredSeconds < requested.MeasurementSeconds - .05 ||
            observed.Operations == 0 || observed.Bytes % (uint)requested.BlockBytes != 0 ||
            observed.Bytes / (uint)requested.BlockBytes != observed.Operations || other.Operations != 0 || other.Bytes != 0)
            throw new InvalidDataException("DiskSpd XML does not match the verified workload, target, or counters.");

        return new(index, parsed.MeasuredSeconds, observed.Bytes, observed.Operations,
            observed.MBps, observed.Iops, observed.AverageLatencyMs, null);
    }
}
