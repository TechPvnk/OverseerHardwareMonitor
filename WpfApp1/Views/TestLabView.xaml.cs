using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using Overseer.Services;
using Overseer.ViewModels;

namespace Overseer.Views;

public partial class TestLabView : UserControl
{
    public TestLabView()
    {
        InitializeComponent();
    }

    private async void StartBenchmark_Click(object sender, RoutedEventArgs e)
    {
        if (DataContext is TestLabViewModel { CanStartTest: true } testLab)
        {
            await testLab.StartBenchmarkAsync();
        }
    }

    private async void StartStress_Click(object sender, RoutedEventArgs e)
    {
        if (DataContext is not TestLabViewModel { CanStartTest: true } testLab) return;

        if (testLab.ShouldShowStressWarning)
        {
            LocalizationService strings = LocalizationService.Instance;
            string message = strings["TestLabStressWarning"];
            if (testLab.IsBatteryPower)
            {
                message += Environment.NewLine + Environment.NewLine + strings["TestLabBatteryWarning"];
            }
            if (MessageBox.Show(Window.GetWindow(this), message, strings["TestLabStressWarningTitle"],
                MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes)
            {
                return;
            }
        }

        await testLab.StartStressAsync();
    }

    private async void StopTest_Click(object sender, RoutedEventArgs e)
    {
        if (DataContext is TestLabViewModel testLab) await testLab.StopAsync();
    }

    private async void Storage_Loaded(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { IsVisible: true, DataContext: StorageBenchmarkViewModel storage })
            await storage.LoadAsync();
    }

    private async void Storage_IsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (sender is FrameworkElement { IsLoaded: true, IsVisible: true, DataContext: StorageBenchmarkViewModel storage })
            await storage.LoadAsync();
    }

    private async void RefreshStorage_Click(object sender, RoutedEventArgs e)
    {
        if (DataContext is TestLabViewModel lab) await lab.Storage.RefreshAsync();
    }

    private async void StartStorage_Click(object sender, RoutedEventArgs e)
    {
        if (DataContext is not TestLabViewModel lab || !lab.Storage.TryCaptureRequest(out var request)) return;

        if (MessageBox.Show(Window.GetWindow(this), lab.Storage.PreparationWarning,
            LocalizationService.Instance["StorageWarningTitle"], MessageBoxButton.YesNo, MessageBoxImage.Warning,
            MessageBoxResult.No) != MessageBoxResult.Yes) return;

        await lab.Storage.StartAsync(request);
    }

    private async void StopStorage_Click(object sender, RoutedEventArgs e)
    {
        if (DataContext is TestLabViewModel { IsStorageBenchmarkRunning: true } lab) await lab.StopAsync();
    }

    private void CopyStorage_Click(object sender, RoutedEventArgs e)
    {
        if (DataContext is not TestLabViewModel { Storage: { HasResult: true } storage }) return;
        try
        {
            Clipboard.SetText(storage.ResultsText);
            storage.SetClipboardError(false);
        }
        catch (ExternalException)
        {
            storage.SetClipboardError(true);
        }
    }

    private void CopyBenchmark_Click(object sender, RoutedEventArgs e)
    {
        if (DataContext is TestLabViewModel { HasBenchmarkResult: true } testLab)
        {
            CopyResult(testLab, "TestLabLastBenchmark", testLab.LastBenchmarkSummary);
        }
    }

    private void CopyStress_Click(object sender, RoutedEventArgs e)
    {
        if (DataContext is TestLabViewModel { HasStressResult: true } testLab)
        {
            CopyResult(testLab, "TestLabLastStress", testLab.LastStressSummary);
        }
    }

    private static void CopyResult(TestLabViewModel testLab, string titleKey, string summary)
    {
        Clipboard.SetText(string.Join(Environment.NewLine,
            LocalizationService.Instance[titleKey], testLab.CpuModel, testLab.CpuCoresThreads, string.Empty, summary));
    }
}
