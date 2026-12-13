namespace Overseer.StorageBenchmarkPoc;

internal enum IoPattern { Sequential, Random }
internal enum IoDirection { Read, Write }

internal sealed record Workload(IoPattern Pattern, int BlockBytes, int QueueDepth, IoDirection Direction)
{
    public const int FileBytes = 16 * 1024 * 1024;
    public const int WarmupSeconds = 0;
    public const int DurationSeconds = 2;
    public const int CooldownSeconds = 0;

    public static IReadOnlyList<Workload> Profiles { get; } =
    [
        new(IoPattern.Sequential, 1 << 20, 8, IoDirection.Read),
        new(IoPattern.Sequential, 1 << 20, 8, IoDirection.Write),
        new(IoPattern.Sequential, 1 << 20, 1, IoDirection.Read),
        new(IoPattern.Sequential, 1 << 20, 1, IoDirection.Write),
        new(IoPattern.Random, 4096, 32, IoDirection.Read),
        new(IoPattern.Random, 4096, 32, IoDirection.Write),
        new(IoPattern.Random, 4096, 1, IoDirection.Read),
        new(IoPattern.Random, 4096, 1, IoDirection.Write)
    ];

    public static Workload Diagnostic => Profiles[2];

    public string[] Flags(bool profileOnly = false) => ToPass(profileOnly).Flags(profileOnly);

    internal DiskSpdPass ToPass(bool profileOnly)
    {
        StorageWorkload shape = (Pattern, QueueDepth) switch
        {
            (IoPattern.Sequential, 8) => StorageWorkload.Sequential1MiBQ8T1,
            (IoPattern.Sequential, 1) => StorageWorkload.Sequential1MiBQ1T1,
            (IoPattern.Random, 32) => StorageWorkload.Random4KiBQ32T1,
            (IoPattern.Random, 1) => StorageWorkload.Random4KiBQ1T1,
            _ => throw new InvalidOperationException("Unsupported diagnostic workload.")
        };
        return DiskSpdPass.Create(shape, Direction == IoDirection.Read ? StorageDirection.Read : StorageDirection.Write,
            WarmupSeconds, DurationSeconds, profileOnly ? 0 : FileBytes);
    }
}
