namespace Overseer.StorageBenchmarkPoc;

internal sealed class BenchmarkFile(VolumeReport volume)
{
    private StorageTestFile? _file;

    public string SessionDirectory => File.SessionDirectory;
    public string Target => File.Target;
    internal StorageTestFile File => _file ?? throw new InvalidOperationException("The diagnostic target is not initialized.");

    public Task PrepareAsync(Workload workload, CancellationToken token, bool profileOnly = false)
    {
        _file = new StorageTestFile(volume, profileOnly ? 0 : Workload.FileBytes);
        return _file.PrepareAsync([workload.BlockBytes], token, createRecoveryRecord: false);
    }

    public string[] CleanUp() => _file?.CleanUp() ?? [];
}

internal static class DiskSpdRunner
{
    private static readonly DiskSpdProcessRunner Runner = new(
        "DD4E57E1E8CCAF5D6437938F8AAB7F17E9A1E6D8FBA8A093006B7CADF16FAEA2", archiveDiagnostic: true);

    public static Task<ProcessResult> RunAsync(BenchmarkFile file, Workload workload, TimeSpan timeout,
        CancellationToken token, bool profileOnly = false) =>
        Runner.RunAsync(file.File, workload.ToPass(profileOnly), timeout, token, profileOnly);
}
