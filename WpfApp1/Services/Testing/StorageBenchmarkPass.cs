using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace Overseer.Services.Testing;

internal sealed class DiskSpdPass
{
    private DiskSpdPass(StorageWorkloadConfiguration configuration) => Configuration = configuration;

    public StorageWorkloadConfiguration Configuration { get; }

    public static DiskSpdPass Create(StorageWorkload workload, StorageDirection direction, int warmupSeconds, int measurementSeconds, long fileBytes)
    {
        if (direction is not (StorageDirection.Read or StorageDirection.Write)) throw new ArgumentOutOfRangeException(nameof(direction));
        if (warmupSeconds is < 0 or > 1 || measurementSeconds is not (2 or 5)) throw new ArgumentOutOfRangeException(nameof(measurementSeconds));
        var (block, depth, random) = workload switch
        {
            StorageWorkload.Sequential1MiBQ8T1 => (StorageBenchmarkProfile.MiB, 8, false),
            StorageWorkload.Sequential1MiBQ1T1 => (StorageBenchmarkProfile.MiB, 1, false),
            StorageWorkload.Random4KiBQ32T1 => (4096, 32, true),
            StorageWorkload.Random4KiBQ1T1 => (4096, 1, true),
            _ => throw new ArgumentOutOfRangeException(nameof(workload))
        };
        return new(new StorageWorkloadConfiguration(workload, direction, block, depth, 1, random, true, false,
            warmupSeconds, measurementSeconds, 0, fileBytes));
    }

    public static DiskSpdPass[] Plan(StorageBenchmarkRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(request.Profile);
        ArgumentNullException.ThrowIfNull(request.Volume);
        StorageDirection[] directions = request.Mode switch
        {
            StorageMode.Read => [StorageDirection.Read],
            StorageMode.Write => [StorageDirection.Write],
            StorageMode.Both => [StorageDirection.Read, StorageDirection.Write],
            _ => throw new ArgumentOutOfRangeException(nameof(request.Mode))
        };
        StorageWorkload[] workloads = request.Workload is { } selected ? [selected] : Enum.GetValues<StorageWorkload>();
        return workloads.SelectMany(workload => directions.Select(direction =>
            Create(workload, direction, request.Profile.WarmupSeconds, request.Profile.MeasurementSeconds, request.Profile.FileBytes))).ToArray();
    }

    public string[] Flags(bool profileOnly)
    {
        var c = Configuration;
        string Flag(string name, int value) => name + value.ToString(CultureInfo.InvariantCulture);
        List<string> args =
        [
            profileOnly ? "-Rpxml" : "-Rxml", "-L", "-Su", "-n", "-t1",
            Flag("-W", c.WarmupSeconds), Flag("-d", c.MeasurementSeconds), "-C0",
            Flag("-b", c.BlockBytes), Flag("-o", c.QueueDepth),
            Flag(c.Random ? "-r" : "-s", c.BlockBytes), c.Direction == StorageDirection.Read ? "-w0" : "-w100"
        ];
        if (c.Direction == StorageDirection.Write) args.Add("-Z1M");
        return args.ToArray();
    }
}
