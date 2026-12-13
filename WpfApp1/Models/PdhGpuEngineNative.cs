using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace Overseer.Models;

internal static partial class PdhGpuEngineNative
{
    internal const string CounterPath = @"\GPU Engine(*)\Utilization Percentage";

    private const uint PdhMoreData = 0x800007D2;
    private const uint PdhFormatDouble = 0x00000200;
    private const uint PdhCStatusValidData = 0x00000000;
    private const uint PdhCStatusNewData = 0x00000001;

    [StructLayout(LayoutKind.Sequential)]
    private struct PdhFormattedCounterValue
    {
        public uint Status;
        public double Value;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PdhFormattedCounterValueItem
    {
        public IntPtr Name;
        public PdhFormattedCounterValue FormattedValue;
    }

    internal sealed record EngineReading(
        long AdapterLuid,
        int PhysicalAdapterIndex,
        int EngineIndex,
        string EngineType,
        double UtilizationPercent,
        int InstanceCount);

    internal sealed record SampleResult(
        IReadOnlyList<EngineReading> Engines,
        IReadOnlyList<string> Errors);

    internal sealed class Sampler : IDisposable
    {
        private readonly object _sync = new();
        private IntPtr _query;
        private readonly IntPtr _counter;
        private bool _disposed;

        private Sampler(IntPtr query, IntPtr counter)
        {
            _query = query;
            _counter = counter;
        }

        public static bool TryCreate(out Sampler? sampler, out IReadOnlyList<string> errors)
        {
            var messages = new List<string>();
            errors = messages;
            sampler = null;
            IntPtr query = IntPtr.Zero;

            try
            {
                uint status = PdhOpenQuery(null, IntPtr.Zero, out query);
                if (status != 0)
                {
                    messages.Add($"PdhOpenQuery failed: 0x{status:X8}");
                    return false;
                }

                status = PdhAddEnglishCounter(query, CounterPath, IntPtr.Zero, out IntPtr counter);
                if (status != 0)
                {
                    messages.Add($"PdhAddEnglishCounter failed for '{CounterPath}': 0x{status:X8}");
                    return false;
                }

                status = PdhCollectQueryData(query);
                if (status != 0)
                {
                    messages.Add($"Initial PdhCollectQueryData failed: 0x{status:X8}");
                    return false;
                }

                sampler = new Sampler(query, counter);
                query = IntPtr.Zero;
                return true;
            }
            catch (Exception ex)
            {
                messages.Add($"GPU Engine counter initialization failed: {ex.GetType().Name}: {ex.Message}");
                return false;
            }
            finally
            {
                if (query != IntPtr.Zero)
                {
                    _ = PdhCloseQuery(query);
                }
            }

        }

        public SampleResult Sample()
        {
            lock (_sync)
            {
                var errors = new List<string>();
                if (_disposed || _query == IntPtr.Zero)
                {
                    errors.Add("GPU Engine sampler is closed.");
                    return new SampleResult(Array.Empty<EngineReading>(), errors);
                }

                uint status = PdhCollectQueryData(_query);
                if (status != 0)
                {
                    errors.Add($"PdhCollectQueryData failed: 0x{status:X8}");
                    return new SampleResult(Array.Empty<EngineReading>(), errors);
                }

                return ReadFormattedArray(_counter, errors);
            }
        }

        public void Dispose()
        {
            lock (_sync)
            {
                if (_disposed)
                {
                    return;
                }

                _disposed = true;
                IntPtr query = _query;
                _query = IntPtr.Zero;
                if (query != IntPtr.Zero)
                {
                    _ = PdhCloseQuery(query);
                }
            }
        }
    }

    public static async Task<SampleResult> SampleAsync(TimeSpan sampleInterval, CancellationToken cancellationToken)
    {
        if (!Sampler.TryCreate(out Sampler? sampler, out IReadOnlyList<string> initializationErrors) ||
            sampler is null)
        {
            return new SampleResult(Array.Empty<EngineReading>(), initializationErrors);
        }

        using (sampler)
        {
            await Task.Delay(sampleInterval, cancellationToken).ConfigureAwait(false);
            SampleResult sample = sampler.Sample();
            return initializationErrors.Count == 0
                ? sample
                : new SampleResult(sample.Engines, initializationErrors.Concat(sample.Errors).ToArray());
        }
    }

    private static SampleResult ReadFormattedArray(IntPtr counter, List<string> errors)
    {
        uint bufferSize = 0;
        uint itemCount = 0;
        uint status = PdhGetFormattedCounterArray(
            counter,
            PdhFormatDouble,
            ref bufferSize,
            ref itemCount,
            IntPtr.Zero);

        if (status != PdhMoreData || bufferSize == 0)
        {
            if (status == 0 && itemCount == 0)
            {
                errors.Add("GPU Engine counter returned no instances.");
            }
            else
            {
                errors.Add($"PdhGetFormattedCounterArray sizing failed: 0x{status:X8}");
            }

            return new SampleResult(Array.Empty<EngineReading>(), errors);
        }

        IntPtr buffer = Marshal.AllocHGlobal(checked((int)bufferSize));
        try
        {
            status = PdhGetFormattedCounterArray(
                counter,
                PdhFormatDouble,
                ref bufferSize,
                ref itemCount,
                buffer);

            if (status != 0)
            {
                errors.Add($"PdhGetFormattedCounterArray failed: 0x{status:X8}");
                return new SampleResult(Array.Empty<EngineReading>(), errors);
            }

            int itemSize = Marshal.SizeOf<PdhFormattedCounterValueItem>();
            var rawReadings = new List<ParsedReading>(checked((int)itemCount));
            for (uint index = 0; index < itemCount; index++)
            {
                IntPtr itemPointer = IntPtr.Add(buffer, checked((int)index * itemSize));
                PdhFormattedCounterValueItem item = Marshal.PtrToStructure<PdhFormattedCounterValueItem>(itemPointer);
                if (item.FormattedValue.Status is not (PdhCStatusValidData or PdhCStatusNewData))
                {
                    continue;
                }

                string? name = Marshal.PtrToStringUni(item.Name);
                if (!TryParseInstance(name, item.FormattedValue.Value, out ParsedReading reading))
                {
                    continue;
                }

                rawReadings.Add(reading);
            }

            EngineReading[] engines = rawReadings
                .GroupBy(reading => new
                {
                    reading.AdapterLuid,
                    reading.PhysicalAdapterIndex,
                    reading.EngineIndex,
                    reading.EngineType
                })
                .Select(group => new EngineReading(
                    group.Key.AdapterLuid,
                    group.Key.PhysicalAdapterIndex,
                    group.Key.EngineIndex,
                    group.Key.EngineType,
                    Math.Clamp(group.Sum(reading => reading.UtilizationPercent), 0d, 100d),
                    group.Count()))
                .OrderBy(reading => reading.PhysicalAdapterIndex)
                .ThenBy(reading => reading.EngineIndex)
                .ToArray();

            return new SampleResult(engines, errors);
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    private static bool TryParseInstance(string? instanceName, double utilization, out ParsedReading reading)
    {
        reading = null!;
        if (string.IsNullOrWhiteSpace(instanceName) || !double.IsFinite(utilization))
        {
            return false;
        }

        Match match = GpuEngineInstanceRegex().Match(instanceName);
        if (!match.Success ||
            !uint.TryParse(match.Groups["high"].Value, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint high) ||
            !uint.TryParse(match.Groups["low"].Value, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint low) ||
            !int.TryParse(match.Groups["physical"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out int physical) ||
            !int.TryParse(match.Groups["engine"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out int engine))
        {
            return false;
        }

        long luid = unchecked((long)(((ulong)high << 32) | low));
        string engineType = Regex.Replace(match.Groups["type"].Value.Trim(), @"#\d+$", string.Empty);
        reading = new ParsedReading(luid, physical, engine, engineType, Math.Max(0d, utilization));
        return true;
    }

    [GeneratedRegex(
        @"luid_0x(?<high>[0-9a-f]+)_0x(?<low>[0-9a-f]+)_phys_(?<physical>\d+)_eng_(?<engine>\d+)_engtype_(?<type>.+)$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex GpuEngineInstanceRegex();

    private sealed record ParsedReading(
        long AdapterLuid,
        int PhysicalAdapterIndex,
        int EngineIndex,
        string EngineType,
        double UtilizationPercent);

    [DllImport("pdh.dll", CharSet = CharSet.Unicode, EntryPoint = "PdhOpenQueryW")]
    private static extern uint PdhOpenQuery(string? dataSource, IntPtr userData, out IntPtr query);

    [DllImport("pdh.dll", CharSet = CharSet.Unicode, EntryPoint = "PdhAddEnglishCounterW")]
    private static extern uint PdhAddEnglishCounter(IntPtr query, string fullCounterPath, IntPtr userData, out IntPtr counter);

    [DllImport("pdh.dll")]
    private static extern uint PdhCollectQueryData(IntPtr query);

    [DllImport("pdh.dll", CharSet = CharSet.Unicode, EntryPoint = "PdhGetFormattedCounterArrayW")]
    private static extern uint PdhGetFormattedCounterArray(
        IntPtr counter,
        uint format,
        ref uint bufferSize,
        ref uint itemCount,
        IntPtr itemBuffer);

    [DllImport("pdh.dll")]
    private static extern uint PdhCloseQuery(IntPtr query);
}
