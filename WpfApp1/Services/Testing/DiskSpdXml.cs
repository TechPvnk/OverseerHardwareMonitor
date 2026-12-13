using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Xml;
using System.Xml.Linq;

namespace Overseer.Services.Testing;

internal sealed record WorkloadResult(string DiskSpdVersion, double MeasuredSeconds, int BlockBytes,
    int QueueDepth, int Workers, int WriteRatio, bool Random, bool Unbuffered, bool WriteThrough, int? Alignment,
    int WarmupSeconds, int RequestedSeconds, int CooldownSeconds, string ProfileTarget, string ResultTarget,
    ulong FileBytes, DirectionResult Read, DirectionResult Write);

internal sealed record DirectionResult(ulong Bytes, ulong Operations, double MBps, double MiBps,
    double Iops, double? AverageLatencyMs);

internal static class DiskSpdXml
{
    public static WorkloadResult Read(string xml)
    {
        using XmlReader reader = XmlReader.Create(new StringReader(xml), new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null,
            MaxCharactersInDocument = 2 * 1024 * 1024
        });
        XElement root = XDocument.Load(reader).Root ?? throw new InvalidDataException("Empty DiskSpd document.");
        if (root.Name != "Results") throw new InvalidDataException("Expected DiskSpd Results.");
        XElement profile = Required(Required(Required(root, "Profile"), "TimeSpans"), "TimeSpan");
        XElement configuration = Required(Required(profile, "Targets"), "Target");
        XElement run = Required(root, "TimeSpan");
        XElement target = Required(Required(run, "Thread"), "Target");
        double seconds = Number(Required(run, "TestTimeSeconds"));
        if (seconds <= 0) throw new InvalidDataException("DiskSpd reported no measured time.");

        XElement? latencies = Optional(run, "Latency");
        DirectionResult Direction(string kind)
        {
            ulong bytes = XmlConvert.ToUInt64(Required(target, kind + "Bytes").Value);
            ulong count = XmlConvert.ToUInt64(Required(target, kind + "Count").Value);
            XElement? latency = latencies is null ? null : Optional(latencies, "Average" + kind + "Milliseconds");
            double bytesPerSecond = bytes / seconds;
            double opsPerSecond = count / seconds;
            if (!double.IsFinite(bytesPerSecond) || !double.IsFinite(opsPerSecond))
                throw new InvalidDataException("DiskSpd reported an invalid throughput or operation rate.");
            return new(bytes, count, bytesPerSecond / 1_000_000, bytesPerSecond / 1_048_576,
                opsPerSecond, latency is null ? null : Number(latency));
        }

        bool random = configuration.Element("Random") is { } randomElement && Number(randomElement) > 0;
        return new(Required(Required(root, "System"), "Tool").Element("Version")?.Value
                ?? throw new InvalidDataException("DiskSpd tool version missing."),
            seconds, Integer(configuration, "BlockSize"), Integer(configuration, "RequestCount"),
            Integer(configuration, "ThreadsPerFile"), Integer(configuration, "WriteRatio"),
            random,
            configuration.Element("DisableOSCache") is { } cache && XmlConvert.ToBoolean(cache.Value),
            configuration.Element("WriteThrough") is { } writeThrough && XmlConvert.ToBoolean(writeThrough.Value),
            (int?)configuration.Element(random ? "Random" : "StrideSize"),
            Integer(profile, "Warmup"), Integer(profile, "Duration"), Integer(profile, "Cooldown"),
            Required(configuration, "Path").Value, Required(target, "Path").Value,
            XmlConvert.ToUInt64(Required(target, "FileSize").Value), Direction("Read"), Direction("Write"));
    }

    private static XElement Required(XElement parent, string name)
    {
        XElement[] nodes = parent.Elements(name).Take(2).ToArray();
        return nodes.Length == 1 ? nodes[0] : throw new InvalidDataException($"Expected one {parent.Name}/{name} element.");
    }

    private static XElement? Optional(XElement parent, string name)
    {
        XElement[] nodes = parent.Elements(name).Take(2).ToArray();
        return nodes.Length < 2 ? nodes.SingleOrDefault()
            : throw new InvalidDataException($"Expected at most one {parent.Name}/{name} element.");
    }

    private static int Integer(XElement element, string key) =>
        int.Parse(Required(element, key).Value, NumberStyles.None, CultureInfo.InvariantCulture);

    private static double Number(XElement element)
    {
        double value = XmlConvert.ToDouble(element.Value);
        return double.IsFinite(value) && value >= 0 ? value : throw new InvalidDataException($"Invalid {element.Name} value.");
    }
}
