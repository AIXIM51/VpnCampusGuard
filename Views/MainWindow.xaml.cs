using System.ComponentModel;
using System.Globalization;
using System.Windows;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media.Animation;
using VpnCampusGuard.ViewModels;

namespace VpnCampusGuard.Views;

public partial class MainWindow : Window
{
    private readonly MainWindowViewModel _viewModel;
    private bool _allowClose;

    public MainWindow(MainWindowViewModel viewModel)
    {
        _viewModel = viewModel ?? throw new ArgumentNullException(nameof(viewModel));
        Resources["JoinListConverter"] = new StringListJoinConverter();
        InitializeComponent();
        var area = SystemParameters.WorkArea;
        MinWidth = Math.Min(MinWidth, area.Width);
        MinHeight = Math.Min(MinHeight, area.Height);
        Width = Math.Min(Width, area.Width);
        Height = Math.Min(Height, area.Height);
        DataContext = _viewModel;
        _viewModel.BackToOverviewRequested += OnBackToOverviewRequested;
        Closed += (_, _) => _viewModel.BackToOverviewRequested -= OnBackToOverviewRequested;
    }

    private void OnViewVisibilityChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (e.NewValue is true && SystemParameters.ClientAreaAnimation)
        {
            ((UIElement)sender).BeginAnimation(OpacityProperty, new DoubleAnimation(.86, 1, TimeSpan.FromMilliseconds(130))
            {
                FillBehavior = FillBehavior.Stop
            });
        }
    }

    private void OnBackToOverviewRequested() => _ = TryReturnToOverviewAsync();

    private void OnWindowKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (_viewModel.IsSettingsViewOpen && !e.Handled && e.Key == Key.Escape)
        {
            e.Handled = true;
            _ = TryReturnToOverviewAsync();
        }
    }

    private void OnWindowPreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (_viewModel.IsSettingsViewOpen && e.ChangedButton == MouseButton.XButton1)
        {
            e.Handled = true;
            _ = TryReturnToOverviewAsync();
        }
    }

    public async Task<bool> TryReturnToOverviewAsync()
    {
        if (!_viewModel.IsSettingsViewOpen) return true;
        SettingsWorkspace.CommitPendingEdits();
        await _viewModel.FlushAutoSaveAsync();
        if (_allowClose) return false;
        _viewModel.OpenOverview();
        return true;
    }

    public void ShowAndActivate()
    {
        if (!IsVisible)
        {
            Show();
        }
        if (WindowState == WindowState.Minimized)
        {
            WindowState = WindowState.Normal;
        }
        Activate();
        Topmost = true;
        Topmost = false;
        Focus();
    }

    public void ForceCloseWindow()
    {
        _allowClose = true;
        Close();
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (_allowClose)
        {
            base.OnClosing(e);
            return;
        }

        e.Cancel = true;
        _ = TryHideToTrayAsync();
    }

    private async Task TryHideToTrayAsync()
    {
        if (_allowClose) return;
        SettingsWorkspace.CommitPendingEdits();
        await _viewModel.FlushAutoSaveAsync();
        await System.Windows.Threading.Dispatcher.Yield();
        if (_allowClose) return;
        foreach (var dialog in OwnedWindows.OfType<UpdateDialogWindow>().ToArray())
            dialog.Owner = null;
        Hide();
    }

    private sealed class StringListJoinConverter : IValueConverter
    {
        public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        {
            if (value is IEnumerable<string> list)
            {
                var text = string.Join(", ", list.Where(s => !string.IsNullOrWhiteSpace(s)));
                return string.IsNullOrEmpty(text) ? "-" : text;
            }
            return "-";
        }

        public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
            throw new NotSupportedException();
    }
}
