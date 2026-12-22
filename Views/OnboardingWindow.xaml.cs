using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Shell;
using System.Windows.Media;
using WinForms = System.Windows.Forms;
using VpnCampusGuard.Contracts;
using VpnCampusGuard.ViewModels;

namespace VpnCampusGuard.Views;

public partial class OnboardingWindow : Window
{
    private readonly OnboardingViewModel _viewModel;
    private bool _allowClose;
    private Rect _workArea;

    public OnboardingWindow(OnboardingViewModel viewModel)
    {
        InitializeComponent();
        _viewModel = viewModel;
        DataContext = viewModel;
        Closing += OnWindowClosing;
        var work = SystemParameters.WorkArea;
        Width = Math.Min(Width, work.Width);
        Height = Math.Min(Height, work.Height);
        MinWidth = Math.Min(MinWidth, Width);
        MinHeight = Math.Min(MinHeight, Height);
        Loaded += (_, _) => ClampToWorkArea();
    }

    public void RefreshConfig(AppConfig config, IReadOnlyList<WiredAdapterCandidate>? adapters = null) => _viewModel.Refresh(config, adapters);
    public void CloseAfterCompletion() { _allowClose = true; Close(); }
    public void ForceClose() { _allowClose = true; Close(); }
    private void OnWindowClosing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        if (_allowClose) return;
        e.Cancel = true;
        _viewModel.SkipCommand.Execute(null);
    }
    public void ShowAtCenter(Window? mainWindow)
    {
        if (mainWindow?.IsVisible == true)
        {
            WindowStartupLocation = WindowStartupLocation.Manual;
            var screen = WinForms.Screen.FromHandle(new WindowInteropHelper(mainWindow).Handle);
            var dpi = VisualTreeHelper.GetDpi(mainWindow);
            _workArea = new Rect(screen.WorkingArea.Left / dpi.DpiScaleX, screen.WorkingArea.Top / dpi.DpiScaleY,
                screen.WorkingArea.Width / dpi.DpiScaleX, screen.WorkingArea.Height / dpi.DpiScaleY);
            Left = mainWindow.Left + (mainWindow.ActualWidth - Width) / 2;
            Top = mainWindow.Top + (mainWindow.ActualHeight - Height) / 2;
            ClampToWorkArea();
        }
        else { WindowStartupLocation = WindowStartupLocation.CenterScreen; _workArea = SystemParameters.WorkArea; }
        if (!IsVisible) Show();
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate(); Topmost = true; Topmost = false; Focus();
    }
    private void ClampToWorkArea()
    {
        if (!IsLoaded || WindowStartupLocation == WindowStartupLocation.CenterScreen) return;
        var area = _workArea.IsEmpty ? SystemParameters.WorkArea : _workArea;
        Left = Math.Clamp(Left, area.Left, Math.Max(area.Left, area.Right - ActualWidth));
        Top = Math.Clamp(Top, area.Top, Math.Max(area.Top, area.Bottom - ActualHeight));
    }
    private void OnWindowKeyDown(object sender, System.Windows.Input.KeyEventArgs e) { if (e.Key == Key.Escape) { e.Handled = true; _viewModel.SkipCommand.Execute(null); } }
    private void OnCaptureClick(object sender, RoutedEventArgs e) => _viewModel.RequestCapture();
    private void OnManualClick(object sender, RoutedEventArgs e) => _viewModel.RequestManual();
    private void OnProcessClick(object sender, RoutedEventArgs e) => _viewModel.RequestProcess();
    private void OnDataDirectoryClick(object sender, RoutedEventArgs e) => _viewModel.OpenDataDirectory();
    private void OnAutoStartClick(object sender, RoutedEventArgs e) => _viewModel.SetAutoStart(!_viewModel.AutoStartEnabled);
    private void OnDarkClick(object sender, RoutedEventArgs e) => _viewModel.SetTheme(AppThemeMode.Dark);
    private void OnLightClick(object sender, RoutedEventArgs e) => _viewModel.SetTheme(AppThemeMode.Light);
    private void OnMascotClick(object sender, RoutedEventArgs e) => _viewModel.SetMascot(!_viewModel.MiniMascotMode);
}
