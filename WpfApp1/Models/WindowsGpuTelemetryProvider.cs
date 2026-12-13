using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Overseer.Models;

internal sealed class WindowsGpuTelemetryProvider
{
    private static readonly TimeSpan CounterSampleInterval = TimeSpan.FromSeconds(1);

    internal sealed record QueryResult<T>(bool Available, int Status, T Value, string? UnavailableReason = null)
        where T : struct;

    internal sealed record PhysicalAdapterTelemetry(
        uint Index,
        QueryResult<D3dKmtNative.AdapterPerformanceData> Performance,
        QueryResult<D3dKmtNative.AdapterPerformanceDataCaps> Capabilities,
        IReadOnlyList<QueryResult<D3dKmtNative.NodePerformanceData>> Nodes);

    internal sealed record AdapterTelemetry(
        DxgiNative.AdapterInfo Dxgi,
        QueryResult<D3dKmtNative.AdapterAddress> Address,
        QueryResult<D3dKmtNative.AdapterType> AdapterType,
        QueryResult<D3dKmtNative.PhysicalAdapterCount> PhysicalAdapterCount,
        IReadOnlyList<PhysicalAdapterTelemetry> PhysicalAdapters,
        IReadOnlyList<PdhGpuEngineNative.EngineReading> Engines,
        double? OverallUtilizationPercent,
        IReadOnlyList<string> Errors);

    internal sealed record DiagnosticReport(
        IReadOnlyList<AdapterTelemetry> Adapters,
        IReadOnlyList<string> Errors,
        TimeSpan CounterSampleInterval,
        TimeSpan Elapsed);

    public async Task<DiagnosticReport> CaptureAsync(CancellationToken cancellationToken = default)
    {
        var stopwatch = Stopwatch.StartNew();
        var errors = new List<string>();
        IReadOnlyList<DxgiNative.AdapterInfo> adapters;

        try
        {
            adapters = DxgiNative.EnumerateAdapters(out IReadOnlyList<string> dxgiErrors);
            errors.AddRange(dxgiErrors);
        }
        catch (Exception ex)
        {
            adapters = Array.Empty<DxgiNative.AdapterInfo>();
            errors.Add($"DXGI enumeration failed: {ex.GetType().Name}: {ex.Message}");
        }

        if (adapters.Count == 0)
        {
            errors.Add("DXGI returned no adapters.");
        }

        PdhGpuEngineNative.SampleResult engineSample =
            await PdhGpuEngineNative.SampleAsync(CounterSampleInterval, cancellationToken).ConfigureAwait(false);
        errors.AddRange(engineSample.Errors);

        var results = new List<AdapterTelemetry>(adapters.Count);
        foreach (DxgiNative.AdapterInfo adapter in adapters)
        {
            cancellationToken.ThrowIfCancellationRequested();
            PdhGpuEngineNative.EngineReading[] engines = engineSample.Engines
                .Where(reading => reading.AdapterLuid == adapter.AdapterLuid)
                .ToArray();

            AdapterTelemetry telemetry = CaptureAdapter(adapter, engines);
            if (telemetry.AdapterType.Available &&
                (telemetry.AdapterType.Value.Value & (1u << 2)) != 0)
            {
                errors.Add($"Skipped software adapter '{adapter.Description}' ({FormatLuid(adapter.AdapterLuid)}).");
                continue;
            }

            results.Add(telemetry);
        }

        PdhGpuEngineNative.EngineReading[] unmatchedEngines = engineSample.Engines
            .Where(reading => adapters.All(adapter => adapter.AdapterLuid != reading.AdapterLuid))
            .ToArray();
        foreach (IGrouping<long, PdhGpuEngineNative.EngineReading> group in unmatchedEngines.GroupBy(reading => reading.AdapterLuid))
        {
            errors.Add($"GPU Engine counters exposed unmatched adapter LUID {FormatLuid(group.Key)} ({group.Count()} engines).");
        }

        stopwatch.Stop();
        return new DiagnosticReport(results, errors, CounterSampleInterval, stopwatch.Elapsed);
    }

    internal static string FormatLuid(long luid)
    {
        uint low = unchecked((uint)luid);
        uint high = unchecked((uint)(luid >> 32));
        return $"0x{high:X8}:0x{low:X8}";
    }

    private static AdapterTelemetry CaptureAdapter(
        DxgiNative.AdapterInfo adapter,
        IReadOnlyList<PdhGpuEngineNative.EngineReading> engines)
    {
        var errors = new List<string>();
        QueryResult<D3dKmtNative.AdapterAddress> address = Unavailable<D3dKmtNative.AdapterAddress>();
        QueryResult<D3dKmtNative.AdapterType> adapterType = Unavailable<D3dKmtNative.AdapterType>();
        QueryResult<D3dKmtNative.PhysicalAdapterCount> physicalCount = Unavailable<D3dKmtNative.PhysicalAdapterCount>();
        var physicalAdapters = new List<PhysicalAdapterTelemetry>();

        try
        {
            if (!D3dKmtNative.AdapterSession.TryOpen(adapter.AdapterLuid, out D3dKmtNative.AdapterSession? session, out int openStatus) ||
                session is null)
            {
                errors.Add($"D3DKMTOpenAdapterFromLuid failed: {FormatStatus(openStatus)}");
            }
            else
            {
                using (session)
                {
                    address = Query<D3dKmtNative.AdapterAddress>(
                        session,
                        D3dKmtNative.QueryAdapterInfoType.AdapterAddress);
                    adapterType = Query<D3dKmtNative.AdapterType>(
                        session,
                        D3dKmtNative.QueryAdapterInfoType.AdapterType);
                    physicalCount = Query<D3dKmtNative.PhysicalAdapterCount>(
                        session,
                        D3dKmtNative.QueryAdapterInfoType.PhysicalAdapterCount);

                    uint count = physicalCount.Available && physicalCount.Value.Count > 0
                        ? Math.Min(physicalCount.Value.Count, 16u)
                        : 1u;

                    for (uint physicalIndex = 0; physicalIndex < count; physicalIndex++)
                    {
                        var performanceInput = new D3dKmtNative.AdapterPerformanceData
                        {
                            PhysicalAdapterIndex = physicalIndex
                        };
                        QueryResult<D3dKmtNative.AdapterPerformanceData> performance = NormalizePerformance(Query(
                            session,
                            D3dKmtNative.QueryAdapterInfoType.AdapterPerformanceData,
                            performanceInput));

                        var capabilitiesInput = new D3dKmtNative.AdapterPerformanceDataCaps
                        {
                            PhysicalAdapterIndex = physicalIndex
                        };
                        QueryResult<D3dKmtNative.AdapterPerformanceDataCaps> capabilities = NormalizeCapabilities(Query(
                            session,
                            D3dKmtNative.QueryAdapterInfoType.AdapterPerformanceDataCaps,
                            capabilitiesInput));

                        int[] nodeOrdinals = engines
                            .Where(engine => engine.PhysicalAdapterIndex == physicalIndex)
                            .Select(engine => engine.EngineIndex)
                            .Append(0)
                            .Distinct()
                            .OrderBy(index => index)
                            .ToArray();

                        var nodes = new List<QueryResult<D3dKmtNative.NodePerformanceData>>(nodeOrdinals.Length);
                        foreach (int nodeOrdinal in nodeOrdinals)
                        {
                            var nodeInput = new D3dKmtNative.NodePerformanceData
                            {
                                NodeOrdinal = checked((uint)nodeOrdinal),
                                PhysicalAdapterIndex = physicalIndex
                            };
                            nodes.Add(NormalizeNodePerformance(Query(
                                session,
                                D3dKmtNative.QueryAdapterInfoType.NodePerformanceData,
                                nodeInput)));
                        }

                        physicalAdapters.Add(new PhysicalAdapterTelemetry(
                            physicalIndex,
                            performance,
                            capabilities,
                            nodes));
                    }
                }
            }
        }
        catch (Exception ex)
        {
            errors.Add($"D3DKMT adapter capture failed: {ex.GetType().Name}: {ex.Message}");
        }

        double? overall = engines.Count == 0
            ? null
            : engines.Max(engine => engine.UtilizationPercent);

        return new AdapterTelemetry(
            adapter,
            address,
            adapterType,
            physicalCount,
            physicalAdapters,
            engines,
            overall,
            errors);
    }

    private static QueryResult<T> Query<T>(
        D3dKmtNative.AdapterSession session,
        D3dKmtNative.QueryAdapterInfoType type)
        where T : struct
    {
        T value = default;
        return Query(session, type, value);
    }

    private static QueryResult<T> Query<T>(
        D3dKmtNative.AdapterSession session,
        D3dKmtNative.QueryAdapterInfoType type,
        T input)
        where T : struct
    {
        T value = input;
        bool available = session.TryQuery(type, ref value, out int status);
        return new QueryResult<T>(available, status, value);
    }

    private static QueryResult<T> Unavailable<T>() where T : struct => new(false, unchecked((int)0xC0000001), default);

    private static QueryResult<D3dKmtNative.AdapterPerformanceData> NormalizePerformance(
        QueryResult<D3dKmtNative.AdapterPerformanceData> result)
    {
        if (!result.Available)
        {
            return result;
        }

        D3dKmtNative.AdapterPerformanceData value = result.Value;
        bool hasTelemetry = value.MemoryFrequency != 0 ||
                            value.MaxMemoryFrequency != 0 ||
                            value.MaxMemoryFrequencyOverclocked != 0 ||
                            value.MemoryBandwidth != 0 ||
                            value.PcieBandwidth != 0 ||
                            value.FanRpm != 0 ||
                            value.Power != 0 ||
                            value.Temperature != 0 ||
                            value.PowerStateOverride != 0;
        return hasTelemetry
            ? result
            : result with
            {
                Available = false,
                UnavailableReason = "query succeeded but the driver returned an empty telemetry payload"
            };
    }

    private static QueryResult<D3dKmtNative.AdapterPerformanceDataCaps> NormalizeCapabilities(
        QueryResult<D3dKmtNative.AdapterPerformanceDataCaps> result)
    {
        if (!result.Available)
        {
            return result;
        }

        D3dKmtNative.AdapterPerformanceDataCaps value = result.Value;
        bool hasCapabilities = value.MaxMemoryBandwidth != 0 ||
                               value.MaxPcieBandwidth != 0 ||
                               value.MaxFanRpm != 0 ||
                               value.TemperatureMax != 0 ||
                               value.TemperatureWarning != 0;
        return hasCapabilities
            ? result
            : result with
            {
                Available = false,
                UnavailableReason = "query succeeded but the driver returned an empty capabilities payload"
            };
    }

    private static QueryResult<D3dKmtNative.NodePerformanceData> NormalizeNodePerformance(
        QueryResult<D3dKmtNative.NodePerformanceData> result)
    {
        if (!result.Available)
        {
            return result;
        }

        D3dKmtNative.NodePerformanceData value = result.Value;
        bool hasTelemetry = value.Frequency != 0 ||
                            value.MaxFrequency != 0 ||
                            value.MaxFrequencyOverclocked != 0 ||
                            value.Voltage != 0 ||
                            value.VoltageMax != 0 ||
                            value.VoltageMaxOverclocked != 0 ||
                            value.MaxTransitionLatency != 0;
        return hasTelemetry
            ? result
            : result with
            {
                Available = false,
                UnavailableReason = "query succeeded but the driver returned an empty node telemetry payload"
            };
    }

    internal static string DescribeUnavailable<T>(QueryResult<T> result)
        where T : struct
    {
        return result.UnavailableReason ?? FormatStatus(result.Status);
    }

    internal static string FormatStatus(int status)
    {
        return unchecked((uint)status) switch
        {
            0x00000000 => "success",
            0xC0000001 => "STATUS_UNSUCCESSFUL (0xC0000001)",
            0xC0000002 => "STATUS_NOT_IMPLEMENTED (0xC0000002)",
            0xC000000D => "STATUS_INVALID_PARAMETER (0xC000000D)",
            0xC00000BB => "STATUS_NOT_SUPPORTED (0xC00000BB)",
            uint value => status >= 0 ? $"success/informational 0x{value:X8}" : $"NTSTATUS 0x{value:X8}"
        };
    }
}
