using System.ComponentModel;
using System.Globalization;
using System.Windows;
using System.Windows.Data;
using System.Windows.Media.Animation;
using VpnCampusGuard.Contracts;
using VpnCampusGuard.ViewModels;
using WpfButton = System.Windows.Controls.Button;

namespace VpnCampusGuard.Views;

public partial class MainWindow : Window
{
    private readonly MainWindowViewModel _viewModel;
    private bool _allowClose;

    public MainWindow(MainWindowViewModel viewModel)
    {
        Resources["JoinListConverter"] = new StringListJoinConverter();
        InitializeComponent();
        Width = Math.Min(Width, SystemParameters.WorkArea.Width);
        Height = Math.Min(Height, SystemParameters.WorkArea.Height);
        _viewModel = viewModel ?? throw new ArgumentNullException(nameof(viewModel));
        DataContext = _viewModel;
    }

    public void SelectSpecialNetworkPage()
    {
        if (FindName("WorkspaceTabs") is System.Windows.Controls.TabControl tabs) tabs.SelectedIndex = 1;
    }

    private void OnPageChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        if (!ReferenceEquals(sender, e.OriginalSource) || !IsLoaded || !SystemParameters.ClientAreaAnimation)
            return;
        if (sender is System.Windows.Controls.TabControl { SelectedContent: FrameworkElement page })
        {
            page.BeginAnimation(OpacityProperty, new DoubleAnimation(.86, 1, TimeSpan.FromMilliseconds(130))
            {
                FillBehavior = FillBehavior.Stop
            });
        }
    }

    private void OnManagedWiredAdapterClick(object sender, RoutedEventArgs e)
    {
        if (sender is System.Windows.Controls.CheckBox { DataContext: WiredAdapterCandidate candidate, IsChecked: bool managed })
            _viewModel.SetManagedWiredAdapter(candidate, managed);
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
        if (!_allowClose)
        {
            // 关闭窗口隐藏至后台托盘，不退出守护进程
            e.Cancel = true;
            Hide();
            return;
        }

        base.OnClosing(e);
    }

    private void OnCaptureCurrentNetworkClick(object sender, RoutedEventArgs e)
    {
        var snapshot = _viewModel.CaptureCurrentPhysicalNetworks();
        var dialog = new NetworkCaptureDialog(snapshot) { Owner = this };
        if (dialog.ShowDialog() == true)
        {
            _viewModel.ApplyCapturedNetworkToSelectedRule(
                dialog.SelectedSsids,
                dialog.SelectedCidrs,
                dialog.SelectedGateways,
                dialog.SelectedDnsSuffixes);
        }
    }

    private void OnPickRunningProcessesClick(object sender, RoutedEventArgs e)
    {
        var candidates = _viewModel.GetRunningProcessCandidates();
        var dialog = new ProcessPickerDialog(candidates) { Owner = this };
        if (dialog.ShowDialog() == true)
        {
            _viewModel.AddSelectedProcesses(dialog.SelectedCandidates);
        }
    }

    private void OnPickRunningVpnFirewallProgramsClick(object sender, RoutedEventArgs e)
    {
        var dialog = new ProcessPickerDialog(_viewModel.GetVpnFirewallCandidates(), "选择要记住的 VPN 程序",
            "只勾选需要在校园网内禁止联网的 VPN 程序。可按程序名或文件位置搜索。",
            "记住所选程序", "已记住") { Owner = this };
        if (dialog.ShowDialog() == true && dialog.SelectedCandidates.Count > 0)
            _viewModel.AddKnownVpnPrograms(dialog.SelectedCandidates.Select(candidate => candidate.ExecutablePath));
    }

    private void OnPickVpnExecutableClick(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = "选择 VPN 程序", Filter = "可执行程序 (*.exe)|*.exe", CheckFileExists = true, Multiselect = true
        };
        if (dialog.ShowDialog(this) == true)
            _viewModel.AddKnownVpnPrograms(dialog.FileNames);
    }

    private void OnRemoveKnownVpnProgramClick(object sender, RoutedEventArgs e)
    {
        if (sender is WpfButton { DataContext: KnownVpnProgramRow row })
            _viewModel.RemoveKnownVpnProgram(row.Path);
    }

    private void OnPickAutoHideProcessesClick(object sender, RoutedEventArgs e)
    {
        var candidates = _viewModel.GetAutoHideProcessCandidates(forExclusions: false);
        var mode = _viewModel.AutoHideMatchModeOptions.First(option => option.Value == _viewModel.NewAutoHideMatchMode).Label;
        var dialog = new ProcessPickerDialog(candidates, "选择要加入隐藏名单的软件",
            $"可按程序名、窗口标题或文件位置搜索。本次加入的软件将设为「{mode}」，添加后可以逐条修改。",
            "添加所选软件", "已添加") { Owner = this };
        if (dialog.ShowDialog() == true && dialog.SelectedCandidates.Count > 0)
            _viewModel.AddSelectedAutoHideProcesses(dialog.SelectedCandidates);
    }

    private void OnPickFullscreenExclusionsClick(object sender, RoutedEventArgs e)
    {
        var candidates = _viewModel.GetAutoHideProcessCandidates(forExclusions: true);
        var dialog = new ProcessPickerDialog(candidates, "选择全屏时不用自动隐藏的软件",
            "可按程序名、窗口标题或文件位置搜索。选中的软件会加入排除白名单。",
            "添加到排除白名单", "已添加") { Owner = this };
        if (dialog.ShowDialog() == true && dialog.SelectedCandidates.Count > 0)
            _viewModel.AddSelectedFullscreenExclusions(dialog.SelectedCandidates);
    }

    private void OnMarkAdapterVpnClick(object sender, RoutedEventArgs e)
    {
        if (sender is WpfButton { Tag: NetworkAdapterInventoryRow row })
        {
            _viewModel.SetAdapterOverrideCommand.Execute(Tuple.Create(row, AdapterOverrideAction.TreatAsVpn));
        }
    }

    private void OnMarkAdapterIgnoreClick(object sender, RoutedEventArgs e)
    {
        if (sender is WpfButton { Tag: NetworkAdapterInventoryRow row })
        {
            _viewModel.SetAdapterOverrideCommand.Execute(Tuple.Create(row, AdapterOverrideAction.Ignore));
        }
    }

    private void OnMarkAdapterAutoClick(object sender, RoutedEventArgs e)
    {
        if (sender is WpfButton { Tag: NetworkAdapterInventoryRow row })
        {
            _viewModel.SetAdapterOverrideCommand.Execute(Tuple.Create(row, AdapterOverrideAction.Auto));
        }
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
