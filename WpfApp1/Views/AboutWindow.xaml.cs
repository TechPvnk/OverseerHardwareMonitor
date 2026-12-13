using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.ServiceProcess;
using System.Windows;
using System.Windows.Navigation;
using LibreHardwareMonitor.Hardware;
using Overseer.Services;

namespace Overseer.Views;

public partial class AboutWindow : Window
{
    private sealed record ComponentCredit(string Name, string Role);

    public AboutWindow()
    {
        InitializeComponent();
        MaxHeight = Math.Min(MaxHeight, SystemParameters.WorkArea.Height);

        var strings = LocalizationService.Instance;
        Assembly assembly = typeof(App).Assembly;
        string? informational = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        string version = informational?.Split('+', 2)[0] ?? AssemblyVersion(assembly);
        VersionText.Text = string.Format(strings.Culture, strings["AboutVersionFormat"], version);

        Components.ItemsSource = new ComponentCredit[]
        {
            new($".NET {Environment.Version}", strings["AboutDesktopRole"]),
            new($"LibreHardwareMonitorLib {AssemblyVersion(typeof(Computer).Assembly)}", strings["AboutSensorsRole"]),
            new($"ServiceController {AssemblyVersion(typeof(ServiceController).Assembly)}", strings["AboutServicesRole"]),
            new(Bundled("PawnIO setup", @"helpers\PawnIO_setup.exe"), strings["AboutPawnIoRole"]),
            new(Bundled("Smartmontools", @"ThirdParty\Smartmontools\bin\smartctl.exe", fields: 2), strings["AboutSmartRole"]),
            new(Bundled("PresentMon", @"ThirdParty\PresentMon\PresentMon.exe", versionWithoutMetadata: "2.5.1"), strings["AboutFpsRole"]),
            new(Bundled("Microsoft DiskSpd", @"ThirdParty\DiskSpd\diskspd.exe"), strings["AboutStorageRole"]),
            new(Bundled("Visual C++ x64 runtime", @"ThirdParty\DiskSpd\vcruntime140.dll"), strings["AboutCppRole"])
        };
    }

    private static string AssemblyVersion(Assembly assembly) =>
        assembly.GetName().Version?.ToString(3) ?? LocalizationService.Instance["AboutUnknownVersion"];

    private static string Bundled(string name, string relativePath, int fields = 3, string? versionWithoutMetadata = null)
    {
        string path = Path.Combine(AppContext.BaseDirectory, relativePath);
        if (!File.Exists(path))
            return $"{name} ({LocalizationService.Instance["AboutNotBundled"]})";

        try
        {
            FileVersionInfo info = FileVersionInfo.GetVersionInfo(path);
            if (!string.IsNullOrWhiteSpace(info.FileVersion))
            {
                Version version = new(info.FileMajorPart, info.FileMinorPart, info.FileBuildPart);
                return $"{name} {version.ToString(fields)}";
            }
        }
        catch (Exception ex) when (ex is IOException or Win32Exception or UnauthorizedAccessException)
        {
            // Component credits remain available when the executable's metadata cannot be read.
        }

        return versionWithoutMetadata is null ? name : $"{name} {versionWithoutMetadata}";
    }

    private void Link_RequestNavigate(object sender, RequestNavigateEventArgs e)
    {
        e.Handled = true;
        if (!e.Uri.IsAbsoluteUri || (e.Uri.Scheme != Uri.UriSchemeHttps && e.Uri.Scheme != Uri.UriSchemeMailto))
            return;

        try
        {
            using var launched = Process.Start(new ProcessStartInfo(e.Uri.AbsoluteUri) { UseShellExecute = true });
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
        {
            AppLog.Write("Could not open an About link.", ex);
            var strings = LocalizationService.Instance;
            MessageBox.Show(this, strings["AboutLinkFailed"], strings["AboutTitle"], MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }
}
