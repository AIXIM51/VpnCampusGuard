using System.ComponentModel;
using System.Globalization;
using System.Windows;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media.Animation;
using VpnCampusGuard.ViewModels;
using MessageBox = System.Windows.MessageBox;

namespace VpnCampusGuard.Views;

public partial class MainWindow : Window
{
    private readonly MainWindowViewModel _viewModel;
    private bool _allowClose;
    private bool _confirmingLeave;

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
        if (!await ConfirmLeaveAsync(hideToTray: false)) return false;
        _viewModel.OpenOverview();
        return true;
    }

    private async Task<bool> ConfirmLeaveAsync(bool hideToTray)
    {
        if (_allowClose || _confirmingLeave) return false;
        if (!_viewModel.IsSettingsViewOpen || !_viewModel.HasPendingChanges) return true;

        _confirmingLeave = true;
        try
        {
            // 等本次 OnClosing 被取消后再进入模态消息循环。
            if (hideToTray) await System.Windows.Threading.Dispatcher.Yield();
            if (_allowClose) return false;
            var options = hideToTray
                ? "是：保存并隐藏到托盘\n否：放弃未保存的更改并隐藏\n取消：继续编辑"
                : "是：保存并返回总览\n否：放弃未保存的更改并返回\n取消：继续编辑";
            var choice = MessageBox.Show(this, "要保存对设置的更改吗？\n\n" + options, "有未保存的更改",
                MessageBoxButton.YesNoCancel, MessageBoxImage.Question, MessageBoxResult.Cancel);
            if (_allowClose) return false;
            if (choice == MessageBoxResult.No)
            {
                _viewModel.DiscardPendingChanges();
                return true;
            }
            if (choice != MessageBoxResult.Yes) return false;

            SettingsWorkspace.IsEnabled = false;
            try
            {
                await _viewModel.SaveCurrentConfigAsync();
                if (_allowClose) return false;
                if (!_viewModel.HasPendingChanges) return true;
                MessageBox.Show(this, _viewModel.StatusMessage, "未能保存设置",
                    MessageBoxButton.OK, MessageBoxImage.Warning);
            }
            catch (Exception ex)
            {
                if (!_allowClose)
                    MessageBox.Show(this, ex.Message, "未能保存设置", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
            finally
            {
                SettingsWorkspace.IsEnabled = true;
            }
            return false;
        }
        finally
        {
            _confirmingLeave = false;
        }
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
        if (!await ConfirmLeaveAsync(hideToTray: true)) return;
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
