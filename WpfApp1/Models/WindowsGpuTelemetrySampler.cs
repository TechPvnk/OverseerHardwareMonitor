using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace Overseer.Models;

internal sealed class WindowsGpuTelemetrySampler : IDisposable
{
    private const uint SoftwareAdapterFlag = 1u << 2;
    private readonly object _sync = new();
    private readonly IReadOnlyList<AdapterState> _adapters;
    private readonly PdhGpuEngineNative.Sampler? _usageSampler;
    private bool _disposed;

    private WindowsGpuTelemetrySampler(
        IReadOnlyList<AdapterState> adapters,
        PdhGpuEngineNative.Sampler? usageSampler)
    {
        _adapters = adapters;
        _usageSampler = usageSampler;
    }

    internal sealed record LiveReading(float? UsagePercent, float? TemperatureCelsius);

    public static bool TryCreate(
        out WindowsGpuTelemetrySampler? sampler,
        out IReadOnlyList<string> errors)
    {
        var messages = new List<string>();
        var adapters = new List<AdapterState>();
        sampler = null;

        try
        {
            IReadOnlyList<DxgiNative.AdapterInfo> dxgiAdapters =
                DxgiNative.EnumerateAdapters(out IReadOnlyList<string> dxgiErrors);
            messages.AddRange(dxgiErrors);
            foreach (DxgiNative.AdapterInfo adapter in dxgiAdapters)
            {
                D3dKmtNative.AdapterSession? session = null;
                bool softwareAdapter = adapter.VendorId == 0x1414 && adapter.DeviceId == 0x008C;

                if (D3dKmtNative.AdapterSession.TryOpen(adapter.AdapterLuid, out session, out int openStatus) &&
                    session is not null)
                {
                    var adapterType = default(D3dKmtNative.AdapterType);
                    if (session.TryQuery(
                            D3dKmtNative.QueryAdapterInfoType.AdapterType,
                            ref adapterType,
                            out _))
                    {
                        softwareAdapter |= (adapterType.Value & SoftwareAdapterFlag) != 0;
                    }
                }
                else
                {
                    messages.Add($"Unable to open GPU adapter '{adapter.Description}' for live D3DKMT telemetry: {WindowsGpuTelemetryProvider.FormatStatus(openStatus)}");
                }

                if (softwareAdapter)
                {
                    session?.Dispose();
                    continue;
                }

                adapters.Add(new AdapterState(adapter, session));
            }
        }
        catch (Exception ex)
        {
            messages.Add($"Unable to initialize live DXGI/D3DKMT telemetry: {ex.GetType().Name}: {ex.Message}");
        }

        PdhGpuEngineNative.Sampler? usageSampler = null;
        if (!PdhGpuEngineNative.Sampler.TryCreate(out usageSampler, out IReadOnlyList<string> pdhErrors))
        {
            messages.AddRange(pdhErrors);
        }

        errors = messages;
        if (adapters.Count == 0 && usageSampler is null)
        {
            return false;
        }

        sampler = new WindowsGpuTelemetrySampler(adapters, usageSampler);
        return true;
    }

    public LiveReading Read(string? gpuName, bool includeTemperature)
    {
        lock (_sync)
        {
            if (_disposed)
            {
                return new LiveReading(null, null);
            }

            AdapterState? adapter = FindAdapter(gpuName);
            if (adapter is null)
            {
                return new LiveReading(null, null);
            }

            float? usage = ReadUsage(adapter.Info.AdapterLuid);
            float? temperature = includeTemperature ? adapter.ReadTemperature() : null;
            return new LiveReading(usage, temperature);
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
            _usageSampler?.Dispose();
            foreach (AdapterState adapter in _adapters)
            {
                adapter.Dispose();
            }
        }
    }

    private float? ReadUsage(long adapterLuid)
    {
        if (_usageSampler is null)
        {
            return null;
        }

        PdhGpuEngineNative.SampleResult sample = _usageSampler.Sample();
        PdhGpuEngineNative.EngineReading[] matchingEngines = sample.Engines
            .Where(engine => engine.AdapterLuid == adapterLuid)
            .ToArray();
        if (matchingEngines.Length == 0)
        {
            return null;
        }

        double usage = matchingEngines.Max(engine => engine.UtilizationPercent);
        return double.IsFinite(usage) ? (float)Math.Clamp(usage, 0d, 100d) : null;
    }

    private AdapterState? FindAdapter(string? gpuName)
    {
        if (_adapters.Count == 0)
        {
            return null;
        }

        if (!string.IsNullOrWhiteSpace(gpuName))
        {
            AdapterState? direct = _adapters.FirstOrDefault(adapter =>
                adapter.Info.Description.Contains(gpuName, StringComparison.OrdinalIgnoreCase) ||
                gpuName.Contains(adapter.Info.Description, StringComparison.OrdinalIgnoreCase));
            if (direct is not null)
            {
                return direct;
            }

            HashSet<string> requestedTokens = Tokenize(gpuName);
            AdapterState? best = null;
            int bestScore = 0;
            bool bestScoreIsTied = false;
            foreach (AdapterState adapter in _adapters)
            {
                int score = requestedTokens.Intersect(Tokenize(adapter.Info.Description)).Count();
                if (score > bestScore)
                {
                    best = adapter;
                    bestScore = score;
                    bestScoreIsTied = false;
                }
                else if (score > 0 && score == bestScore)
                {
                    bestScoreIsTied = true;
                }
            }

            if (best is not null && bestScore >= 2 && !bestScoreIsTied)
            {
                return best;
            }
        }

        return _adapters.Count == 1 ? _adapters[0] : null;
    }

    private static HashSet<string> Tokenize(string value)
    {
        return Regex.Matches(value, "[A-Za-z0-9]+")
            .Select(match => match.Value.ToUpperInvariant())
            .Where(token => token.Length > 1)
            .ToHashSet(StringComparer.Ordinal);
    }

    private sealed class AdapterState : IDisposable
    {
        private D3dKmtNative.AdapterSession? _session;

        public AdapterState(DxgiNative.AdapterInfo info, D3dKmtNative.AdapterSession? session)
        {
            Info = info;
            _session = session;
        }

        public DxgiNative.AdapterInfo Info { get; }

        public float? ReadTemperature()
        {
            if (_session is null)
            {
                return null;
            }

            try
            {
                var data = new D3dKmtNative.AdapterPerformanceData
                {
                    PhysicalAdapterIndex = 0
                };
                if (!_session.TryQuery(
                        D3dKmtNative.QueryAdapterInfoType.AdapterPerformanceData,
                        ref data,
                        out _))
                {
                    return null;
                }

                float celsius = data.Temperature / 10f;
                return celsius is > 0 and <= 200 ? celsius : null;
            }
            catch
            {
                return null;
            }
        }

        public void Dispose()
        {
            _session?.Dispose();
            _session = null;
        }
    }
}
