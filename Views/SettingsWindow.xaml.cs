using System.ComponentModel;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using VpnCampusGuard.Contracts;
using VpnCampusGuard.ViewModels;
using WpfButton = System.Windows.Controls.Button;
using WinForms = System.Windows.Forms;

namespace VpnCampusGuard.Views;

public sealed class SettingsTab : System.Windows.Controls.TabItem
{
    public SettingsSection Section { get; set; }
    public string? GroupTitle { get; set; }
}

public partial class SettingsWindow : Window
{
    private readonly MainWindowViewModel _viewModel;
    private bool _forceClose;
    private bool _confirmingClose;

    public SettingsWindow(MainWindowViewModel viewModel)
    {
        _viewModel = viewModel ?? throw new ArgumentNullException(nameof(viewModel));
        InitializeComponent();
        DataContext = viewModel;
    }

    public SettingsSection CurrentSection =>
        Sections.SelectedItem is SettingsTab tab ? tab.Section : SettingsSection.SpecialNetwork;

    public void ShowAtCenter(Window? mainWindow, SettingsSection? targetSection = null)
    {
        if (targetSection is { } section)
            Sections.SelectedItem = Sections.Items.Cast<SettingsTab>().Single(tab => tab.Section == section);

        if (!IsVisible)
        {
            var area = SystemParameters.WorkArea;
            if (mainWindow is { IsVisible: true, WindowState: not WindowState.Minimized })
            {
                var screen = WinForms.Screen.FromHandle(new WindowInteropHelper(mainWindow).Handle).WorkingArea;
                var dpi = VisualTreeHelper.GetDpi(mainWindow);
                area = new Rect(screen.Left / dpi.DpiScaleX, screen.Top / dpi.DpiScaleY,
                    screen.Width / dpi.DpiScaleX, screen.Height / dpi.DpiScaleY);
                WindowStartupLocation = WindowStartupLocation.Manual;
            }

            MinWidth = Math.Min(MinWidth, area.Width);
            MinHeight = Math.Min(MinHeight, area.Height);
            Width = Math.Min(Width, area.Width);
            Height = Math.Min(Height, area.Height);
            Left = area.Left + (area.Width - Width) / 2;
            Top = area.Top + (area.Height - Height) / 2;
            Show();
        }
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
        Topmost = true;
        Topmost = false;
        Focus();
        if (Sections.SelectedItem is SettingsTab selected) selected.BringIntoView();
    }

    private void OnWindowKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key != Key.Escape) return;
        e.Handled = true;
        Close();
    }

    public void ForceClose()
    {
        _forceClose = true;
        Close();
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        base.OnClosing(e);
        if (_forceClose || e.Cancel)
        {
            if (_forceClose && !e.Cancel) DetachOwnedWindows();
            return;
        }
        if (_confirmingClose)
        {
            e.Cancel = true;
            return;
        }
        if (!_viewModel.HasPendingChanges)
        {
            DetachOwnedWindows();
            return;
        }

        e.Cancel = true;
        _confirmingClose = true;
        // 等本次关闭事件返回，再弹出确认框并按需重新关闭。
        Dispatcher.InvokeAsync(ConfirmCloseAsync);
    }

    private void DetachOwnedWindows()
    {
        foreach (Window owned in OwnedWindows.Cast<Window>().ToArray())
        {
            if (owned is UpdateDialogWindow)
                owned.Owner = null;
        }
    }

    private async Task ConfirmCloseAsync()
    {
        try
        {
            if (_forceClose) return;
            var choice = System.Windows.MessageBox.Show(this,
                "要保存对设置的更改吗？\n\n是：保存并关闭\n否：放弃未保存的更改并关闭\n取消：继续编辑",
                "有未保存的更改", MessageBoxButton.YesNoCancel, MessageBoxImage.Question, MessageBoxResult.Cancel);
            if (_forceClose || choice == MessageBoxResult.Cancel) return;
            if (choice == MessageBoxResult.Yes)
            {
                IsEnabled = false;
                await _viewModel.SaveCurrentConfigAsync();
                if (_forceClose) return;
                IsEnabled = true;
                if (_viewModel.HasPendingChanges)
                {
                    System.Windows.MessageBox.Show(this, _viewModel.StatusMessage, "未能保存设置",
                        MessageBoxButton.OK, MessageBoxImage.Warning);
                    return;
                }
            }
            else if (choice == MessageBoxResult.No)
            {
                _viewModel.DiscardPendingChanges();
            }
            ForceClose();
        }
        finally
        {
            _confirmingClose = false;
        }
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
}
