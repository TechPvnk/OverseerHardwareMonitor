using System;
using System.Collections.Generic;
using System.Linq;

namespace Overseer.Services.Testing;

public enum StorageProfileKind { Quick, Standard }
public enum StorageWorkload { Sequential1MiBQ8T1, Sequential1MiBQ1T1, Random4KiBQ32T1, Random4KiBQ1T1 }
public enum StorageDirection { Read, Write }
public enum StorageMode { Read, Write, Both }
public enum StorageBenchmarkState { Idle, Preparing, Running, Stopping, Completed, Cancelled, Error }
public enum StorageBenchmarkPhase { Validation, Recovery, Preparation, StartTelemetry, Measurement, EndTelemetry, Cleanup }
public enum StorageFailureKind { InvalidRequest, HelperUnavailable, VolumeUnavailable, Recovery, FilePreparation, ProcessExit, Timeout, InvalidResult, ProcessTermination, Cleanup, Unexpected, InsufficientSpace, AccessDenied, FileInUse, DeviceIo }

public sealed class StorageBenchmarkProfile
{
    public const int MiB = 1024 * 1024;
    public StorageProfileKind Kind { get; }
    public int FileSizeMiB { get; }
    public int Passes { get; }
    public int WarmupSeconds => Kind == StorageProfileKind.Quick ? 0 : 1;
    public int MeasurementSeconds => Kind == StorageProfileKind.Quick ? 2 : 5;
    public long FileBytes => (long)FileSizeMiB * MiB;

    public StorageBenchmarkProfile(StorageProfileKind kind, int? fileSizeMiB = null, int? passes = null)
    {
        if (kind is not (StorageProfileKind.Quick or StorageProfileKind.Standard))
            throw new ArgumentOutOfRangeException(nameof(kind));
        int size = fileSizeMiB ?? (kind == StorageProfileKind.Quick ? 512 : 1024);
        int count = passes ?? (kind == StorageProfileKind.Quick ? 1 : 3);
        if (size is not (512 or 1024 or 4096)) throw new ArgumentOutOfRangeException(nameof(fileSizeMiB));
        if (count is not (1 or 3 or 5)) throw new ArgumentOutOfRangeException(nameof(passes));
        Kind = kind;
        FileSizeMiB = size;
        Passes = count;
    }
}

public sealed record StorageVolumeSelection(string MountPoint, string VolumeId, string Label, string FileSystem);
internal enum StorageVolumeBlock { None, NotLocal, Unavailable, ReadOnly, FileSystem, SectorSize }
internal sealed record StorageVolumeOption(string MountPoint, StorageVolumeSelection? Selection,
    string? DeviceModel, string? Bus, bool? IncursSeekPenalty, ulong? Capacity, ulong? Free, StorageVolumeBlock Block,
    StorageDriveHealth? Health);
public sealed record StorageBenchmarkRequest(StorageVolumeSelection Volume, StorageBenchmarkProfile Profile,
    StorageMode Mode = StorageMode.Both, StorageWorkload? Workload = null);

public sealed record StorageWorkloadConfiguration(StorageWorkload Workload, StorageDirection Direction,
    int BlockBytes, int QueueDepth, int Workers, bool Random, bool Unbuffered, bool WriteThrough,
    int WarmupSeconds, int MeasurementSeconds, int CooldownSeconds, long FileBytes);
public sealed record StorageBenchmarkProgress(StorageBenchmarkState State, StorageBenchmarkPhase Phase,
    StorageWorkloadConfiguration? Workload, int CurrentPass, int PassesPerWorkload,
    int CompletedStages, int TotalStages, TimeSpan Elapsed)
{
    public TimeSpan? PassStartedAt { get; init; }
    public StorageDriveHealth? StartingHealth { get; init; }
    public StorageDriveHealth? LatestHealth { get; init; }
    public int? PeakTemperatureC { get; init; }
    public double? CompletedFraction => TotalStages > 0 ? (double)CompletedStages / TotalStages : null;
}
public sealed record StorageBenchmarkFailure(StorageBenchmarkPhase Phase, StorageFailureKind Kind, string Message, int? ExitCode = null)
{
    public int? WindowsError { get; init; }
    public StorageWorkloadConfiguration? Workload { get; init; }
    public int? Pass { get; init; }
}
public sealed record StoragePassResult(int Pass, double? Seconds, ulong? Bytes, ulong? Operations,
    double? MBps, double? Iops, double? AverageLatencyMs, StorageBenchmarkFailure? Failure)
{
    public ulong? PeakHelperCommitBytes { get; init; }
}
public sealed record StorageBenchmarkResult(StorageWorkloadConfiguration Configuration, int ExpectedPasses,
    IReadOnlyList<StoragePassResult> Passes, int ValidPasses, double? MedianMBps, double? MedianIops, double? MedianLatencyMs)
{
    internal static StorageBenchmarkResult Summarize(StorageWorkloadConfiguration configuration,
        int expectedPasses, IEnumerable<StoragePassResult> measurements)
    {
        var passes = Array.AsReadOnly(measurements.ToArray());
        var valid = passes.Where(pass => pass.Failure is null && pass.MBps.HasValue && pass.Iops.HasValue).ToArray();
        return new(configuration, expectedPasses, passes, valid.Length, Median(valid.Select(pass => pass.MBps)),
            Median(valid.Select(pass => pass.Iops)), Median(valid.Select(pass => pass.AverageLatencyMs)));
    }

    private static double? Median(IEnumerable<double?> samples)
    {
        var values = samples.OfType<double>().Order().ToArray();
        int middle = values.Length / 2;
        if (values.Length == 0) return null;
        return values.Length % 2 == 1 ? values[middle] : (values[middle - 1] + values[middle]) / 2;
    }
}

public sealed record StorageDriveHealth(DateTimeOffset ObservedAt, bool? SmartPassed, int? TemperatureC,
    string? PowerOnHours, string? HostReads, string? HostWrites);
public sealed record StorageBenchmarkTelemetry(StorageDriveHealth? Start, StorageDriveHealth? End, int? PeakObservedTemperatureC, string? Detail);
public sealed record StorageBenchmarkRunResult(string BenchmarkVersion, string? DiskSpdVersion, StorageBenchmarkState State,
    StorageBenchmarkRequest Request, TimeSpan Elapsed, bool CancellationRequested, IReadOnlyList<StorageBenchmarkResult> Workloads,
    IReadOnlyList<StorageBenchmarkFailure> Failures, StorageBenchmarkTelemetry Telemetry)
{
    public DateTimeOffset StartedAt { get; init; }
}
