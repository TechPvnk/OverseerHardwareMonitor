using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Overseer.Services.Testing;

internal sealed class StorageTelemetryProvider(SmartctlService smartctl)
{
    public async Task<StorageDriveHealth?> ReadAsync(VolumeReport volume, CancellationToken token)
    {
        string? serial = DirectSerial(volume);
        if (serial is null) return null;

        SmartctlRefreshResult refresh = await smartctl.GetReportsAsync(forceRefresh: true, cancellationToken: token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        var match = FindMatch(refresh.Reports, serial);
        return ToHealth(match);
    }

    internal static SmartctlDriveReport? FindMatch(System.Collections.Generic.IEnumerable<SmartctlDriveReport> reports, string serial)
    {
        var matches = reports.Where(report => report.IsAvailable &&
            string.Equals(report.SerialNumber?.Trim(), serial, StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
        return matches.Length == 1 ? matches[0] : null;
    }

    internal static StorageDriveHealth? ToHealth(SmartctlDriveReport? report) =>
        report is null ? null : new(DateTimeOffset.UtcNow, report.SmartPassed, report.TemperatureCelsius,
            report.PowerOnHours, report.HostReads, report.HostWrites);

    internal static string? DirectSerial(VolumeReport volume)
    {
        if (volume.Disks.Count != 1) return null;
        DiskReport disk = volume.Disks[0];
        if (disk.Bus is not ("SATA" or "ATA" or "NVMe" or "SAS")) return null;
        string? serial = disk.Serial?.Trim();
        if (string.IsNullOrWhiteSpace(serial) || serial.Length < 4 || serial.All(character => character == '0') ||
            serial.Equals("Unknown", StringComparison.OrdinalIgnoreCase)) return null;
        return serial;
    }

    internal static StorageBenchmarkTelemetry Summarize(StorageDriveHealth? start, StorageDriveHealth? end, string? detail,
        int? observedPeak = null)
    {
        int? peak = observedPeak ?? start?.TemperatureC;
        if (end?.TemperatureC is int last && (!peak.HasValue || last > peak.Value)) peak = last;
        return new(start, end, peak, detail);
    }
}
