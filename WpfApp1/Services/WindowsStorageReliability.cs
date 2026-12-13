using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Management;
using System.Runtime.InteropServices;
using System.Windows.Data;

namespace Overseer.Services;

public sealed record WindowsReliabilityMetric(string LabelKey, string Value)
{
    public string Label => LocalizationService.Instance[LabelKey];
}

public sealed record WindowsStorageReliabilityReport(IReadOnlyList<WindowsReliabilityMetric> Metrics);

public sealed class WindowsReliabilityLabelConverter : IMultiValueConverter
{
    public object Convert(object[] values, Type targetType, object parameter, CultureInfo culture) =>
        values[0] is WindowsReliabilityMetric metric ? metric.Label : string.Empty;

    public object[] ConvertBack(object value, Type[] targetTypes, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

internal static class WindowsStorageReliability
{
    private const string Namespace = @"root\Microsoft\Windows\Storage";
    private static readonly (string Property, string Unit)[] Counters =
    [
        ("Temperature", " \u00b0C"), ("TemperatureMax", " \u00b0C"), ("PowerOnHours", ""),
        ("StartStopCycleCount", ""), ("StartStopCycleCountMax", ""),
        ("LoadUnloadCycleCount", ""), ("LoadUnloadCycleCountMax", ""),
        ("Wear", "%"), ("ReadErrorsTotal", ""), ("ReadErrorsCorrected", ""), ("ReadErrorsUncorrected", ""),
        ("WriteErrorsTotal", ""), ("WriteErrorsCorrected", ""), ("WriteErrorsUncorrected", ""),
        ("ReadLatencyMax", " ms"), ("WriteLatencyMax", " ms"), ("FlushLatencyMax", " ms")
    ];

    public static WindowsStorageReliabilityReport Read(uint? diskNumber, string? serialNumber)
    {
        if (diskNumber is uint number)
        {
            var metrics = TryReadAssociated($"SELECT * FROM MSFT_Disk WHERE Number = {number.ToString(CultureInfo.InvariantCulture)}",
                "MSFT_DiskToStorageReliabilityCounter", _ => true);
            if (metrics.Count > 0) return new(metrics);
        }

        // The physical-disk DeviceId is not necessarily the Windows disk number.
        if (IsUsableSerial(serialNumber))
        {
            return new(TryReadAssociated("SELECT * FROM MSFT_PhysicalDisk", "MSFT_PhysicalDiskToStorageReliabilityCounter",
                disk => string.Equals(ReadString(disk, "SerialNumber"), serialNumber, StringComparison.OrdinalIgnoreCase)));
        }

        return new(Array.Empty<WindowsReliabilityMetric>());
    }

    private static IReadOnlyList<WindowsReliabilityMetric> TryReadAssociated(string query, string association, Func<ManagementObject, bool> match)
    {
        try
        {
            using var disks = new ManagementObjectSearcher(Namespace, query, Options());
            using var diskResults = disks.Get();
            string? relativePath = null;
            foreach (ManagementObject disk in diskResults)
            {
                using (disk)
                {
                    if (!match(disk)) continue;
                    if (relativePath is not null) return Array.Empty<WindowsReliabilityMetric>();
                    relativePath = disk.Path.RelativePath;
                }
            }

            if (!string.IsNullOrEmpty(relativePath))
            {
                using var searcher = new ManagementObjectSearcher(Namespace,
                    $"ASSOCIATORS OF {{{relativePath}}} WHERE AssocClass = {association} ResultClass = MSFT_StorageReliabilityCounter", Options());
                using var results = searcher.Get();
                foreach (ManagementObject counters in results)
                {
                    using (counters)
                    {
                        var values = counters.Properties.Cast<PropertyData>().ToDictionary(field => field.Name, field => field.Value);
                        return BuildMetrics(name => values.GetValueOrDefault(name));
                    }
                }
            }
        }
        catch (Exception ex) when (ex is ManagementException or UnauthorizedAccessException or COMException)
        {
            Debug.WriteLine($"Windows storage reliability counters unavailable: {ex.Message}");
        }

        return Array.Empty<WindowsReliabilityMetric>();
    }

    private static EnumerationOptions Options() => new() { Rewindable = false, Timeout = TimeSpan.FromSeconds(3) };

    internal static bool IsUsableSerial(string? serial) =>
        !string.IsNullOrWhiteSpace(serial) && serial.Any(c => char.IsLetterOrDigit(c) && c != '0')
        && !string.Equals(serial, "Unknown", StringComparison.OrdinalIgnoreCase)
        && !string.Equals(serial, "N/A", StringComparison.OrdinalIgnoreCase);

    internal static IReadOnlyList<WindowsReliabilityMetric> BuildMetrics(Func<string, object?> read)
    {
        var metrics = new List<WindowsReliabilityMetric>();
        foreach (var (property, unit) in Counters)
        {
            if (!ulong.TryParse(Convert.ToString(read(property), CultureInfo.InvariantCulture), NumberStyles.None,
                CultureInfo.InvariantCulture, out ulong value)) continue;

            // A provider's zero error count is data, but 0 C/255 C is not useful disk telemetry.
            if (((property is "Temperature" or "TemperatureMax") && (value is 0 or >= 255))
                || (property == "Wear" && value >= 255)) continue;

            metrics.Add(new("Reliability" + property, value.ToString(CultureInfo.InvariantCulture) + unit));
        }

        if (read("ManufactureDate") is string date && !string.IsNullOrWhiteSpace(date))
            metrics.Add(new("ReliabilityManufactureDate", date.Trim()));

        return metrics;
    }

    private static string? ReadString(ManagementObject item, string name) => (item.Properties[name]?.Value as string)?.Trim();
}
