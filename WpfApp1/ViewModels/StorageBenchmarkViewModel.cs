using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Overseer.Models;
using Overseer.Services;
using Overseer.Services.Testing;

namespace Overseer.ViewModels;

public sealed class StorageBenchmarkVolume : INotifyPropertyChanged
{
    internal StorageBenchmarkVolume(StorageVolumeOption option) => Option = option;
    internal StorageVolumeOption Option { get; private set; }
    public bool IsSupported => Option.Block == StorageVolumeBlock.None;
    public string Name => string.Join(" / ", new[] { Option.MountPoint.TrimEnd('\\'), Option.Selection?.Label, Option.DeviceModel }
        .Where(value => !string.IsNullOrWhiteSpace(value)).Distinct(StringComparer.OrdinalIgnoreCase));
    public string Details => IsSupported
        ? string.Join("  |  ", new[] { Media, StorageBenchmarkViewModel.F("StorageCapacity", StorageBenchmarkViewModel.Space(Option.Capacity)),
            StorageBenchmarkViewModel.F("StorageFree", StorageBenchmarkViewModel.Space(Option.Free)) }.Where(value => !string.IsNullOrEmpty(value)))
        : StorageBenchmarkViewModel.L("StorageVolume" + Option.Block);
    private string? Media => Option.Bus switch
    {
        "NVMe" => "NVMe SSD",
        "ATA" or "SATA" or "SAS" when Option.IncursSeekPenalty is true => Option.Bus + " HDD",
        "ATA" or "SATA" or "SAS" when Option.IncursSeekPenalty is false => Option.Bus + " SSD",
        "Unknown" => null,
        _ => Option.Bus
    };
    internal void Relocalize() => PropertyChanged?.Invoke(this, new(nameof(Details)));
    internal void Update(StorageVolumeOption option)
    {
        Option = option;
        PropertyChanged?.Invoke(this, new(string.Empty));
    }
    public event PropertyChangedEventHandler? PropertyChanged;
}

public sealed record StorageScoreRow(string Name, string Description, string Read, string Write);

public sealed class StorageBenchmarkViewModel : INotifyPropertyChanged
{
    internal const string Empty = "\u2014";
    private static readonly int[] Sizes = [512, 1024, 4096];
    private static readonly int[] Passes = [1, 3, 5];
    private static readonly (StorageWorkload Workload, string Name, string Tip)[] Workloads =
    [
        (StorageWorkload.Sequential1MiBQ8T1, "SEQ 1MiB Q8T1", "StorageSeq8"),
        (StorageWorkload.Sequential1MiBQ1T1, "SEQ 1MiB Q1T1", "StorageSeq1"),
        (StorageWorkload.Random4KiBQ32T1, "RND 4KiB Q32T1", "StorageRnd32"),
        (StorageWorkload.Random4KiBQ1T1, "RND 4KiB Q1T1", "StorageRnd1")
    ];
    private readonly TestLabViewModel _lab;
    private readonly StorageBenchmarkService _engine;
    private readonly ObservableCollection<StorageBenchmarkVolume> _volumes = new();
    private StorageBenchmarkVolume? _selectedVolume;
    private bool _refreshing;
    private bool _loaded;
    private bool _helperReady;
    private bool _scanFailed;
    private bool _useFahrenheit;
    private bool _clipboardError;
    private int _profileIndex = 1;
    private int _sizeIndex = 1;
    private int _runsIndex = 1;
    private int _modeIndex = 2;

    internal StorageBenchmarkViewModel(TestLabViewModel lab, StorageBenchmarkService engine)
    {
        _lab = lab;
        _engine = engine;
        Volumes = new(_volumes);
    }

    public ReadOnlyObservableCollection<StorageBenchmarkVolume> Volumes { get; }
    public StorageBenchmarkVolume? SelectedVolume
    {
        get => _selectedVolume;
        set
        {
            if (ReferenceEquals(value, _selectedVolume)) return;
            _selectedVolume = value;
            Changed();
        }
    }
    public int ProfileIndex
    {
        get => _profileIndex;
        set
        {
            if (value is not (0 or 1) || _profileIndex == value) return;
            _profileIndex = value;
            _sizeIndex = _runsIndex = value;
            Changed();
        }
    }
    public int SizeIndex { get => _sizeIndex; set { if (value is >= 0 and < 3 && value != _sizeIndex) { _sizeIndex = value; Changed(); } } }
    public int RunsIndex { get => _runsIndex; set { if (value is >= 0 and < 3 && value != _runsIndex) { _runsIndex = value; Changed(); } } }
    public int ModeIndex { get => _modeIndex; set { if (value is >= 0 and < 3 && value != _modeIndex) { _modeIndex = value; Changed(); } } }
    private StorageBenchmarkProfile Profile => new(_profileIndex == 0 ? StorageProfileKind.Quick : StorageProfileKind.Standard,
        Sizes[_sizeIndex], Passes[_runsIndex]);
    private StorageMode Mode => _modeIndex switch { 0 => StorageMode.Read, 1 => StorageMode.Write, _ => StorageMode.Both };
    public bool Running => _lab.IsStorageBenchmarkRunning;
    public bool CanStop => Running && _lab.CanStopTest;
    public bool CanConfigure => !Running && !_refreshing;
    public bool CanStart => CanConfigure && _lab.CanStartTest && _helperReady && SelectedVolume?.IsSupported == true && HasSpace;
    private bool HasSpace => SelectedVolume?.Option.Free is ulong free &&
        free >= (ulong)Profile.FileBytes + StorageTestFile.FreeSpaceReserve;
    private StorageBenchmarkRunResult? Attempt => Running ? null : _lab.LastStorageAttempt;
    public bool HasResult => Attempt is not null;
    public string VolumeName => SelectedVolume?.Name ?? L("StorageChooseVolume");
    public string SpaceNote => F("StorageSpaceNote", Space((ulong)Profile.FileBytes));
    public string Availability => _refreshing ? L("StorageScanning") : _scanFailed ? L("StorageScanFailed")
        : !Volumes.Any(volume => volume.IsSupported) && _loaded ? L("StorageNoVolumes")
        : SelectedVolume is { IsSupported: true } && !HasSpace && !_lab.IsTestRunning
            ? F("StorageInsufficientSpace", Space((ulong)Profile.FileBytes + StorageTestFile.FreeSpaceReserve)) : "";
    public string HelperNotice => _loaded && !_helperReady && !_scanFailed ? L("StorageHelperUnavailable") : "";
    public string BusyNotice => _lab.IsTestRunning && !Running ? F("StorageOtherTest", _lab.ActiveTestName) : "";
    public string ClipboardNotice => _clipboardError ? L("StorageCopyFailed") : "";
    public string PreparationWarning => F(Mode == StorageMode.Read ? "StorageReadConfirmation" : "StorageWriteConfirmation",
        VolumeName, Space((ulong)Profile.FileBytes));
    public string Status => _lab.StorageProgress.State != StorageBenchmarkState.Idle ? DescribeProgress(_lab.StorageProgress)
        : _refreshing ? L("StorageScanning")
        : _loaded && (!_helperReady || !Volumes.Any(volume => volume.IsSupported)) ? L("StorageUnavailable")
        : SelectedVolume is null ? L("StorageSelectDrive") : L("TestLabReady");
    public string ProgressDetail
    {
        get
        {
            var progress = _lab.StorageProgress;
            if (progress.Workload is { } work && progress.CurrentPass > 0)
                return F("StorageProgressDetail", Name(work.Workload), progress.CurrentPass, progress.PassesPerWorkload, Elapsed(progress.Elapsed));
            return progress.State == StorageBenchmarkState.Idle ? "" : Elapsed(progress.Elapsed);
        }
    }
    public string FailureNotice => Attempt is { } attempt ? string.Join(Environment.NewLine,
        attempt.Failures.Select(DescribeFailure).Distinct()) : "";
    private static string DescribeFailure(StorageBenchmarkFailure failure)
    {
        string message = L("StorageFailure" + failure.Kind);
        if (failure.Workload is { } work && failure.Pass is int pass)
            message = F("StoragePassFailure", Name(work.Workload), L("Storage" + work.Direction), pass, message);
        if (failure.WindowsError is int windowsError) message += " " + F("StorageWindowsError", windowsError);
        if (failure.ExitCode is int exitCode && exitCode != 0) message += " " + F("StorageHelperExitCode", exitCode);
        return message;
    }
    private StorageDriveHealth? CurrentHealth => Running ? _lab.StorageProgress.LatestHealth : SelectedVolume?.Option.Health;
    private StorageDriveHealth? Health => Running ? CurrentHealth
        : Attempt is { } attempt ? attempt.Telemetry.End ?? attempt.Telemetry.Start : CurrentHealth;
    public string SelectedDriveTemperature => Temperature(SelectedVolume?.Option.Health?.TemperatureC);
    public string SelectedDriveHealth => HealthText(SelectedVolume?.Option.Health?.SmartPassed);
    public string StartTemperature => Temperature((Running ? _lab.StorageProgress.StartingHealth : Attempt?.Telemetry.Start)?.TemperatureC);
    public string LiveTemperature => Temperature(Running ? CurrentHealth?.TemperatureC : null);
    public string PeakTemperature => Temperature(Running ? _lab.StorageProgress.PeakTemperatureC : Attempt?.Telemetry.PeakObservedTemperatureC);
    public string EndTemperature => Temperature(Attempt?.Telemetry.End?.TemperatureC);
    public string DriveHealth => HealthText(Health?.SmartPassed);
    public string Method => F("StorageMethod", Profile.WarmupSeconds, Profile.MeasurementSeconds);

    public IReadOnlyList<StorageScoreRow> Scores => Workloads.Select(work =>
        new StorageScoreRow(work.Name, L(work.Tip), Speed(Find(work.Workload, StorageDirection.Read)),
            Speed(Find(work.Workload, StorageDirection.Write)))).ToArray();
    public IReadOnlyList<TestLabResultRow> Summary => Attempt is { } attempt
        ? [
            new(L("StorageVolume"), string.Join(" / ", new[] { attempt.Request.Volume.MountPoint.TrimEnd('\\'),
                attempt.Request.Volume.Label }.Where(part => !string.IsNullOrWhiteSpace(part)))),
            new(L("StorageBenchmarkVersion"), attempt.BenchmarkVersion),
            new(L("StorageDiskSpdVersion"), attempt.DiskSpdVersion ?? Empty),
            new(L("StorageDate"), attempt.StartedAt == default ? Empty : attempt.StartedAt.ToLocalTime().ToString("g", CultureInfo.CurrentCulture)),
            new(L("StorageProfile"), L("Storage" + attempt.Request.Profile.Kind)),
            new(L("StorageSize"), Space((ulong)attempt.Request.Profile.FileBytes)),
            new(L("StorageRuns"), attempt.Request.Profile.Passes.ToString(CultureInfo.CurrentCulture)),
            new(L("StorageMode"), L("Storage" + attempt.Request.Mode)),
            new(L("TestLabPeakTemperature"), PeakTemperature),
            new(L("TestLabResult"), DescribeState(attempt.State))
        ] : [];

    public string ResultsText
    {
        get
        {
            if (!HasResult) return "";
            var builder = new StringBuilder().AppendLine(L("TestLabStorageBenchmark"));
            foreach (var row in Summary) builder.AppendLine($"{row.Label}: {row.Value}");
            builder.AppendLine().AppendLine($"{L("StorageWorkload")}\t{L("StorageReadSpeed")}\t{L("StorageWriteSpeed")}");
            foreach (var row in Scores) builder.AppendLine($"{row.Name}\t{row.Read}\t{row.Write}");
            if (FailureNotice.Length != 0) builder.AppendLine().AppendLine(FailureNotice);
            return builder.ToString().TrimEnd();
        }
    }

    internal Task LoadAsync() => _loaded ? Task.CompletedTask : RefreshAsync();

    internal async Task RefreshAsync()
    {
        if (!CanConfigure) return;
        _refreshing = true;
        _scanFailed = false;
        Changed();
        try
        {
            var (volumes, helperReady) = await _engine.DiscoverAsync();
            _helperReady = helperReady;
            UpdateVolumes(volumes);
        }
        catch (Exception ex) when (StorageTestFile.IsFileException(ex))
        {
            _scanFailed = true;
            _helperReady = false;
        }
        finally
        {
            _loaded = true;
            _refreshing = false;
            Changed();
        }
    }

    private void UpdateVolumes(StorageVolumeOption[] discovered)
    {
        var selected = SelectedVolume;
        var retained = selected?.Option.Selection is { } previous ? discovered.FirstOrDefault(option =>
            option.Block == StorageVolumeBlock.None &&
            string.Equals(option.Selection?.VolumeId, previous.VolumeId, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(option.MountPoint, previous.MountPoint, StringComparison.OrdinalIgnoreCase)) : null;
        if (retained is null) SelectedVolume = null;

        // Do not reset the ItemsSource: WPF would clear the selected item even if the volume has not changed.
        for (int i = _volumes.Count - 1; i >= 0; i--)
            if (retained is null || !ReferenceEquals(_volumes[i], selected)) _volumes.RemoveAt(i);

        for (int i = 0; i < discovered.Length; i++)
        {
            var option = discovered[i];
            if (ReferenceEquals(option, retained) && selected is not null && _volumes.Contains(selected))
                selected.Update(option);
            else
                _volumes.Insert(i, new(option));
        }
    }

    internal bool TryCaptureRequest(out StorageBenchmarkRequest request)
    {
        if (CanStart && SelectedVolume?.Option.Selection is { } volume)
        {
            request = new(volume, Profile, Mode);
            return true;
        }
        request = null!;
        return false;
    }

    internal async Task StartAsync(StorageBenchmarkRequest confirmedRequest)
    {
        if (!TryCaptureRequest(out var current) || current.Volume != confirmedRequest.Volume ||
            current.Mode != confirmedRequest.Mode || current.Profile.Kind != confirmedRequest.Profile.Kind ||
            current.Profile.FileSizeMiB != confirmedRequest.Profile.FileSizeMiB || current.Profile.Passes != confirmedRequest.Profile.Passes)
            return;
        _clipboardError = false;
        await _lab.StartStorageBenchmarkAsync(confirmedRequest);
        await RefreshAsync();
    }

    internal void SetClipboardError(bool failed)
    {
        _clipboardError = failed;
        PropertyChanged?.Invoke(this, new(nameof(ClipboardNotice)));
    }

    internal void SetTemperatureUnit(bool useFahrenheit)
    {
        if (_useFahrenheit == useFahrenheit) return;
        _useFahrenheit = useFahrenheit;
        Changed();
    }

    internal void Changed() => PropertyChanged?.Invoke(this, new(string.Empty));

    internal void ProgressChanged()
    {
        foreach (string property in new[] { nameof(Status), nameof(ProgressDetail), nameof(CanStop), nameof(StartTemperature),
            nameof(LiveTemperature), nameof(PeakTemperature), nameof(DriveHealth) })
            PropertyChanged?.Invoke(this, new(property));
    }

    internal void Relocalize()
    {
        foreach (var volume in Volumes) volume.Relocalize();
        Changed();
    }

    internal static string DescribeProgress(StorageBenchmarkProgress progress)
    {
        if (progress.State == StorageBenchmarkState.Preparing && progress.Phase == StorageBenchmarkPhase.Preparation)
            return L("StoragePreparingFile");
        if (progress.State == StorageBenchmarkState.Running)
        {
            if (progress.Phase == StorageBenchmarkPhase.EndTelemetry) return L("StorageFinalizing");
            if (progress.Workload is { } work)
            {
                if (progress.PassStartedAt is not { } start) return L("TestLabPreparing");
                if (progress.Elapsed - start < TimeSpan.FromSeconds(work.WarmupSeconds))
                    return L("StorageWarmingUp");
                return L((work.Random ? "StorageRandom" : "StorageSequential") + work.Direction);
            }
        }
        return DescribeState(progress.State);
    }

    private static string DescribeState(StorageBenchmarkState state) =>
        L(state == StorageBenchmarkState.Idle ? "TestLabReady" : "TestLab" + state);
    private StorageBenchmarkResult? Find(StorageWorkload workload, StorageDirection direction) => Attempt?.Workloads
        .FirstOrDefault(result => result.Configuration.Workload == workload && result.Configuration.Direction == direction);
    private static string Speed(StorageBenchmarkResult? result) => result is { MedianMBps: double speed } &&
        result.ValidPasses == result.ExpectedPasses ? speed.ToString("N2", CultureInfo.CurrentCulture) : Empty;
    private static string Name(StorageWorkload workload) => Workloads.First(row => row.Workload == workload).Name;
    private string Temperature(int? value) => value is int c && TemperatureStatusService.IsAvailableTemperature(c)
        ? $"{(_useFahrenheit ? c * 1.8 + 32 : c):0.#} \u00B0{(_useFahrenheit ? "F" : "C")}" : Empty;
    private static string HealthText(bool? passed) => passed is null ? Empty : L(passed.Value ? "StorageSmartPassed" : "StorageSmartFailed");
    private static string Elapsed(TimeSpan time) => $"{(long)time.TotalHours:00}:{time.Minutes:00}:{time.Seconds:00}";
    internal static string Space(ulong? bytes) => bytes is not ulong size ? Empty
        : size >= 1024UL * StorageBenchmarkProfile.MiB ? $"{size / (1024d * StorageBenchmarkProfile.MiB):0.##} GiB"
        : $"{size / (double)StorageBenchmarkProfile.MiB:0.##} MiB";
    internal static string F(string key, params object[] args) => string.Format(CultureInfo.CurrentCulture, L(key), args);
    internal static string L(string key) => LocalizationService.Instance[key];
    public event PropertyChangedEventHandler? PropertyChanged;
}
