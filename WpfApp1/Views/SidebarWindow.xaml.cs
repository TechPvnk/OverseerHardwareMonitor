using System;
using System.ComponentModel;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using Overseer.Services;
using Overseer.ViewModels;
using FormsScreen = System.Windows.Forms.Screen;

namespace Overseer.Views;

public partial class SidebarWindow : Window
{
    private const int ExtendedStyleIndex = -20;
    private const long TopmostStyle = 0x00000008L;
    private const long TransparentStyle = 0x00000020L;
    private const long NoActivateStyle = 0x08000000L;
    private const double VerticalSidebarWidth = 320d;
    private const double VerticalMinimumHeight = 220d;
    private const double HorizontalMinimumHeight = 150d;
    private const double SidebarChromeHeight = 86d;
    private const uint SetPositionNoSize = 0x0001;
    private const uint SetPositionNoMove = 0x0002;
    private const uint SetPositionNoZOrder = 0x0004;
    private const uint SetPositionNoActivate = 0x0010;
    private const uint GetWindowPrevious = 3;
    private static readonly IntPtr TopmostWindow = new(-1);
    private static readonly object DisplayMenuTag = new();
    private readonly SidebarViewModel _viewModel;
    private readonly DispatcherTimer _clickThroughTimer;
    private readonly DispatcherTimer _alwaysOnTopTimer;
    private bool _isDragging;

    public SidebarWindow(SidebarViewModel viewModel)
    {
        InitializeComponent();
        _viewModel = viewModel;
        DataContext = viewModel;
        Loaded += SidebarWindow_Loaded;
        DpiChanged += SidebarWindow_DpiChanged;
        _clickThroughTimer = new DispatcherTimer(DispatcherPriority.Input)
        {
            Interval = TimeSpan.FromMilliseconds(50d)
        };
        _clickThroughTimer.Tick += ClickThroughTimer_Tick;
        _alwaysOnTopTimer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromMilliseconds(500d)
        };
        _alwaysOnTopTimer.Tick += AlwaysOnTopTimer_Tick;
        IsVisibleChanged += SidebarWindow_IsVisibleChanged;
        _viewModel.PropertyChanged += ViewModelPropertyChanged;
    }

    public bool IsClickThrough
    {
        get => _viewModel.IsClickThrough;
        set => _viewModel.IsClickThrough = value;
    }

    public event EventHandler? ClickThroughChanged;

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        ApplyClickThrough();
    }

    private void SidebarWindow_Loaded(object sender, RoutedEventArgs e)
    {
        QueuePreferredBounds();
        UpdateAlwaysOnTopTimer();
    }

    private void ViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(SidebarViewModel.ShowMinMax)
            || e.PropertyName == nameof(SidebarViewModel.VisibleModuleCount)
            || e.PropertyName == nameof(SidebarViewModel.DockEdge))
        {
            QueuePreferredBounds();
        }
        else if (e.PropertyName == nameof(SidebarViewModel.IsClickThrough))
        {
            ApplyClickThrough();
            ClickThroughChanged?.Invoke(this, EventArgs.Empty);
        }
        else if (e.PropertyName == nameof(SidebarViewModel.IsAlwaysOnTop))
        {
            UpdateAlwaysOnTopTimer();
        }
    }

    private void SidebarWindow_IsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e) => UpdateAlwaysOnTopTimer();

    private void UpdateAlwaysOnTopTimer()
    {
        if (IsVisible && _viewModel.IsAlwaysOnTop)
        {
            _alwaysOnTopTimer.Start();
        }
        else
        {
            _alwaysOnTopTimer.Stop();
        }
    }

    private void AlwaysOnTopTimer_Tick(object? sender, EventArgs e)
    {
        if (!IsVisible || !_viewModel.IsAlwaysOnTop || WindowState == WindowState.Minimized)
        {
            return;
        }

        RestoreTopmostIfNeeded(new WindowInteropHelper(this).Handle, GetForegroundWindow());
    }

    private static void RestoreTopmostIfNeeded(IntPtr handle, IntPtr foreground)
    {
        if (handle == IntPtr.Zero || (IsNativeTopmost(handle) && !IsCoveredByForegroundWindow(handle, foreground)))
        {
            return;
        }

        SetWindowPos(handle, TopmostWindow, 0, 0, 0, 0, SetPositionNoMove | SetPositionNoSize | SetPositionNoActivate);
    }

    private static bool IsNativeTopmost(IntPtr handle) =>
        (GetWindowLongPtr(handle, ExtendedStyleIndex).ToInt64() & TopmostStyle) != 0;

    private static bool IsCoveredByForegroundWindow(IntPtr handle, IntPtr foreground)
    {
        if (foreground == IntPtr.Zero || foreground == handle || !IsNativeTopmost(foreground))
        {
            return false;
        }

        // Keep Overseer's own menus and dialogs above the sidebar.
        if (GetWindowThreadProcessId(foreground, out uint processId) == 0 || processId == (uint)Environment.ProcessId
            || !GetWindowRect(handle, out NativeRect sidebarBounds)
            || !GetWindowRect(foreground, out NativeRect foregroundBounds)
            || !sidebarBounds.Intersects(foregroundBounds))
        {
            return false;
        }

        // The game can raise the same HWND again without changing the foreground window.
        IntPtr previous = handle;
        for (int i = 0; i < 256; i++)
        {
            previous = GetWindow(previous, GetWindowPrevious);
            if (previous == IntPtr.Zero)
            {
                break;
            }
            if (previous == foreground)
            {
                return true;
            }
        }

        return false;
    }

    private void QueuePreferredBounds()
    {
        Dispatcher.BeginInvoke(ApplyPreferredBounds, DispatcherPriority.Loaded);
    }

    private void ApplyClickThrough()
    {
        IntPtr handle = new WindowInteropHelper(this).Handle;
        if (handle == IntPtr.Zero)
        {
            return;
        }

        long styles = GetWindowLongPtr(handle, ExtendedStyleIndex).ToInt64();
        bool keepHeaderInteractive = _viewModel.IsClickThrough && IsCursorOverHeaderControl();
        long updatedStyles = _viewModel.IsClickThrough
            ? keepHeaderInteractive
                ? (styles | NoActivateStyle) & ~TransparentStyle
                : styles | NoActivateStyle | TransparentStyle
            : styles & ~(NoActivateStyle | TransparentStyle);
        if (updatedStyles != styles)
        {
            SetWindowLongPtr(handle, ExtendedStyleIndex, new IntPtr(updatedStyles));
        }

        if (_viewModel.IsClickThrough)
        {
            _clickThroughTimer.Start();
        }
        else
        {
            _clickThroughTimer.Stop();
        }
    }

    private void ClickThroughTimer_Tick(object? sender, EventArgs e) => ApplyClickThrough();

    private bool IsCursorOverHeaderControl()
    {
        if (!GetCursorPos(out NativePoint cursorPosition))
        {
            return false;
        }

        Point windowPoint = PointFromScreen(new Point(cursorPosition.X, cursorPosition.Y));
        return IsPointInside(AlwaysOnTopButton, windowPoint)
            || IsPointInside(SidebarSettingsButton, windowPoint)
            || IsPointInside(CloseButton, windowPoint)
            || IsPointInside(OpacityButton, windowPoint)
            || IsPointInside(TopDockButton, windowPoint)
            || IsPointInside(LeftDockButton, windowPoint)
            || IsPointInside(RightDockButton, windowPoint)
            || IsPointInside(BottomDockButton, windowPoint);
    }

    private bool IsPointInside(FrameworkElement element, Point windowPoint)
    {
        if (!element.IsVisible || element.ActualWidth <= 0d || element.ActualHeight <= 0d)
        {
            return false;
        }

        Point origin = element.TranslatePoint(new Point(0d, 0d), this);
        return new Rect(origin, element.RenderSize).Contains(windowPoint);
    }

    private void ApplyPreferredBounds()
    {
        if (_isDragging)
        {
            return;
        }

        FormsScreen screen = ResolveDockScreen();
        System.Drawing.Rectangle workArea = screen.WorkingArea;
        DpiScale dpi = VisualTreeHelper.GetDpi(this);
        bool horizontal = IsHorizontalDock();
        MinHeight = horizontal ? HorizontalMinimumHeight : VerticalMinimumHeight;
        Width = horizontal
            ? Math.Max(MinWidth, (workArea.Width / dpi.DpiScaleX) - 24d)
            : VerticalSidebarWidth;
        UpdateLayout();
        ApplyModuleLayout(horizontal);
        ModulesPanel.Measure(new Size(Math.Max(1d, ModulesScrollViewer.ViewportWidth), double.PositiveInfinity));
        double preferredHeight = SidebarChromeHeight + ModulesPanel.DesiredSize.Height;
        double maximumHeight = Math.Max(MinHeight, (workArea.Height / dpi.DpiScaleY) - 24d);
        Height = Math.Min(preferredHeight, maximumHeight);
        UpdateLayout();

        IntPtr handle = new WindowInteropHelper(this).Handle;
        if (handle == IntPtr.Zero || !GetWindowRect(handle, out NativeRect windowRect))
        {
            return;
        }

        int horizontalMargin = Math.Max(8, (int)Math.Round(12d * dpi.DpiScaleX));
        int verticalMargin = Math.Max(8, (int)Math.Round(12d * dpi.DpiScaleY));
        int x;
        int y;
        switch (_viewModel.DockEdge)
        {
            case SidebarDockEdge.Top:
                x = workArea.Left + horizontalMargin;
                y = workArea.Top + verticalMargin;
                break;
            case SidebarDockEdge.Bottom:
                x = workArea.Left + horizontalMargin;
                y = workArea.Bottom - windowRect.Height - verticalMargin;
                break;
            case SidebarDockEdge.Left:
                x = workArea.Left + horizontalMargin;
                y = workArea.Top + verticalMargin;
                break;
            default:
                x = workArea.Right - windowRect.Width - horizontalMargin;
                y = workArea.Top + verticalMargin;
                break;
        }
        SetWindowPos(handle, IntPtr.Zero, x, y, 0, 0, SetPositionNoSize | SetPositionNoZOrder | SetPositionNoActivate);
    }

    private bool IsHorizontalDock() => _viewModel.DockEdge is SidebarDockEdge.Top or SidebarDockEdge.Bottom;

    private void ApplyModuleLayout(bool horizontal)
    {
        ModulesPanel.Orientation = horizontal ? Orientation.Horizontal : Orientation.Vertical;
        double availableWidth = Math.Max(1d, ModulesScrollViewer.ViewportWidth);
        int visibleModules = Math.Max(1, _viewModel.VisibleModuleCount);
        double horizontalCardWidth = availableWidth / visibleModules;

        foreach (UIElement child in ModulesPanel.Children)
        {
            if (child is not FrameworkElement module)
            {
                continue;
            }

            if (horizontal)
            {
                module.Width = horizontalCardWidth;
                module.Margin = new Thickness(0d, 0d, 0d, 0d);
            }
            else
            {
                module.ClearValue(WidthProperty);
                module.Margin = new Thickness(0d, 0d, 0d, 5d);
            }
        }
    }

    private FormsScreen ResolveDockScreen()
    {
        string? configuredName = SidebarSettingsService.Instance.Settings.MonitorDeviceName;
        FormsScreen? configured = FormsScreen.AllScreens.FirstOrDefault(
            screen => string.Equals(screen.DeviceName, configuredName, StringComparison.OrdinalIgnoreCase));
        if (configured is not null)
        {
            return configured;
        }

        FormsScreen fallback = FormsScreen.PrimaryScreen ?? FormsScreen.FromHandle(new WindowInteropHelper(this).Handle);
        RememberMonitor(fallback);
        return fallback;
    }

    private static void RememberMonitor(FormsScreen screen)
    {
        SidebarSettings settings = SidebarSettingsService.Instance.Settings;
        if (string.Equals(settings.MonitorDeviceName, screen.DeviceName, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        settings.MonitorDeviceName = screen.DeviceName;
        SidebarSettingsService.Instance.Save();
    }

    private void SidebarWindow_DpiChanged(object sender, DpiChangedEventArgs e) => QueuePreferredBounds();

    private void Header_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.LeftButton == MouseButtonState.Pressed)
        {
            _isDragging = true;
            try
            {
                DragMove();
            }
            finally
            {
                _isDragging = false;
            }

            RememberMonitor(ResolvePointerScreen());
            QueuePreferredBounds();
        }
    }

    private FormsScreen ResolvePointerScreen()
    {
        if (GetCursorPos(out NativePoint cursorPosition))
        {
            return FormsScreen.FromPoint(new System.Drawing.Point(cursorPosition.X, cursorPosition.Y));
        }

        IntPtr handle = new WindowInteropHelper(this).Handle;
        return handle != IntPtr.Zero
            ? FormsScreen.FromHandle(handle)
            : FormsScreen.PrimaryScreen ?? FormsScreen.AllScreens[0];
    }

    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        if (e.Key == Key.F5)
        {
            _viewModel.Telemetry.ResetStatistics();
            e.Handled = true;
            return;
        }

        base.OnPreviewKeyDown(e);
    }

    private void CloseButton_Click(object sender, RoutedEventArgs e)
    {
        Close();
    }

    private void SidebarSettingsButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button button && button.ContextMenu is not null)
        {
            button.ContextMenu.PlacementTarget = button;
            button.ContextMenu.IsOpen = true;
        }
    }

    private void SidebarContextMenu_Opened(object sender, RoutedEventArgs e)
    {
        if (sender is not ContextMenu menu)
        {
            return;
        }

        FormsScreen selectedScreen = ResolveDockScreen();
        FormsScreen[] screens = FormsScreen.AllScreens;
        MenuItem[] existingDisplayItems = menu.Items
            .OfType<MenuItem>()
            .Where(item => ReferenceEquals(item.Tag, DisplayMenuTag))
            .ToArray();
        foreach (MenuItem item in existingDisplayItems)
        {
            menu.Items.Remove(item);
        }

        for (int index = 0; index < screens.Length; index++)
        {
            FormsScreen screen = screens[index];
            string displayName = string.Format(LocalizationService.Instance["SidebarDisplayFormat"], index + 1);
            string primaryLabel = screen.Primary
                ? $" ({LocalizationService.Instance["SidebarPrimaryDisplay"]})"
                : string.Empty;
            MenuItem item = new()
            {
                Header = $"{displayName}{primaryLabel} - {screen.Bounds.Width} x {screen.Bounds.Height}",
                IsCheckable = true,
                IsChecked = string.Equals(screen.DeviceName, selectedScreen.DeviceName, StringComparison.OrdinalIgnoreCase),
                StaysOpenOnClick = false,
                Tag = DisplayMenuTag
            };
            item.Click += (_, _) => SelectDisplay(screen);
            menu.Items.Insert(2 + index, item);
        }
    }

    private void SelectDisplay(FormsScreen screen)
    {
        RememberMonitor(screen);
        QueuePreferredBounds();
    }

    private void DriveMenuButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button button)
        {
            return;
        }

        ContextMenu menu = new()
        {
            PlacementTarget = button,
            Style = (Style)FindResource("SidebarContextMenuStyle"),
            ItemContainerStyle = (Style)FindResource("SidebarContextMenuItemStyle")
        };

        foreach (MainViewModel.DriveTemperatureViewModel drive in _viewModel.Telemetry.DriveTemperatures)
        {
            MenuItem item = new()
            {
                Header = drive.Name,
                IsCheckable = true,
                IsChecked = ReferenceEquals(drive, _viewModel.SelectedDrive)
            };
            item.Click += (_, _) => _viewModel.SelectDrive(drive);
            menu.Items.Add(item);
        }

        if (menu.Items.Count > 0)
        {
            menu.IsOpen = true;
        }
    }

    protected override void OnClosed(EventArgs e)
    {
        Loaded -= SidebarWindow_Loaded;
        DpiChanged -= SidebarWindow_DpiChanged;
        IsVisibleChanged -= SidebarWindow_IsVisibleChanged;
        _viewModel.PropertyChanged -= ViewModelPropertyChanged;
        _clickThroughTimer.Stop();
        _clickThroughTimer.Tick -= ClickThroughTimer_Tick;
        _alwaysOnTopTimer.Stop();
        _alwaysOnTopTimer.Tick -= AlwaysOnTopTimer_Tick;
        _viewModel.Dispose();
        base.OnClosed(e);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;

        public int Width => Right - Left;
        public int Height => Bottom - Top;

        public bool Intersects(NativeRect other) =>
            Left < other.Right && Right > other.Left && Top < other.Bottom && Bottom > other.Top;
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetCursorPos(out NativePoint point);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetWindowRect(IntPtr window, out NativeRect rectangle);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr window, out uint processId);

    [DllImport("user32.dll")]
    private static extern IntPtr GetWindow(IntPtr window, uint command);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowPos(
        IntPtr window,
        IntPtr insertAfter,
        int x,
        int y,
        int width,
        int height,
        uint flags);

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
    private static extern IntPtr GetWindowLongPtr(IntPtr window, int index);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")]
    private static extern IntPtr SetWindowLongPtr(IntPtr window, int index, IntPtr newValue);
}
