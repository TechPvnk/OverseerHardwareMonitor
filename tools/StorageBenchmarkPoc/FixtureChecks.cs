using System.Xml;

namespace Overseer.StorageBenchmarkPoc;

internal static class FixtureChecks
{
    public static void Run()
    {
        string sample = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "fixtures", "diskspd-2.3-seq-read.xml"));
        WorkloadResult result = DiskSpdXml.Read(sample);
        Require(result.DiskSpdVersion == "2.3.0", "Version");
        Require(result.MeasuredSeconds == 2 && result.Read.Bytes == 1041235968 && result.Read.Operations == 993, "Counters");
        Require(Math.Abs(result.Read.MBps - 520.617984) < 1e-6 && result.Read.MiBps == 496.5 && result.Read.Iops == 496.5, "Units");
        Require(result.Read.AverageLatencyMs == 2.008 && result.Write.AverageLatencyMs is null && result.Write.Bytes == 0, "Latency");
        Require(result.Workers == 1 && result.QueueDepth == 1 && result.Unbuffered && !result.Random, "Configuration");
        Refuse(sample.Replace("<TestTimeSeconds>2.00</TestTimeSeconds>", "<TestTimeSeconds>0</TestTimeSeconds>"));
        Refuse(sample.Replace("2.00</TestTimeSeconds>", "5e-324</TestTimeSeconds>"));
        Refuse(sample.Replace("</Latency>", "<AverageReadMilliseconds>2.008</AverageReadMilliseconds></Latency>"));
        Refuse("<!DOCTYPE Results [<!ELEMENT Results ANY>]><Results/>");
        Refuse("<Results/>");
        Require(Workload.Profiles.Count == 8 && Workload.Profiles.Distinct().Count() == 8, "Workload matrix");
        foreach (string invalid in new[] { "", "*0", "#1", @"\\.\PhysicalDrive0", @"\\server\share", @"C:\user\file", "C:" + (char)0 })
        {
            try { _ = VolumeDiscovery.Get(invalid); }
            catch (ArgumentException) { continue; }
            throw new InvalidOperationException($"Unsafe volume selector accepted: {invalid}");
        }
        Console.WriteLine("DiskSpd XML fixtures, workload matrix, and volume-selector checks passed.");
    }

    private static void Refuse(string xml)
    {
        try { _ = DiskSpdXml.Read(xml); }
        catch (Exception ex) when (ex is InvalidDataException or XmlException) { return; }
        throw new InvalidOperationException("Invalid DiskSpd XML was accepted.");
    }

    private static void Require(bool value, string label)
    {
        if (!value) throw new InvalidOperationException($"Unexpected fixture result: {label}");
    }
}
